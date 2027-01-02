import Foundation
import Darwin

final class UdpDiscovery {
    private struct PeerState {
        let nodeId: String
        var ip: String
        var port: Int
        var count: Int
        var totalSize: Int64
        var lastSeen: Date
        var generation: Int64 = 1
        var manifestLoaded: Bool = false
        var chatHash: String = ""
        var lastFetchedChatHash: String = ""
        var files: [RemoteFileItem] = []
    }

    let nodeId: String = Protocol.generateNodeId()
    private let server: HttpFileServer
    private let onRemoteFilesUpdated: ([RemoteFileItem]) -> Void
    private let onPeerCountUpdated: (Int) -> Void

    private let lock = NSLock()
    private var peers: [String: PeerState] = [:]
    private var udpFd: Int32 = -1
    private var running = false
    private var suspendedInBackground = false
    private var sessionGen: UInt64 = 0
    private var beaconTimer: DispatchSourceTimer?
    private let rxQueue = DispatchQueue(label: "com.lanflash.udp.rx", qos: .userInitiated)
    private let txQueue = DispatchQueue(label: "com.lanflash.udp.tx", qos: .utility)

    init(
        server: HttpFileServer,
        onRemoteFilesUpdated: @escaping ([RemoteFileItem]) -> Void,
        onPeerCountUpdated: @escaping (Int) -> Void = { _ in }
    ) {
        self.server = server
        self.onRemoteFilesUpdated = onRemoteFilesUpdated
        self.onPeerCountUpdated = onPeerCountUpdated
    }

    func start() {
        lock.lock()
        if running && udpFd >= 0 {
            lock.unlock()
            return
        }
        lock.unlock()

        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return }

        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))

        var sin = sockaddr_in()
        sin.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        sin.sin_family = sa_family_t(AF_INET)
        sin.sin_port = Protocol.discoveryPort.bigEndian
        sin.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bindRes = withUnsafePointer(to: &sin) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bindRes == 0 else {
            Darwin.close(fd)
            return
        }

        lock.lock()
        if running && udpFd >= 0 {
            lock.unlock()
            Darwin.close(fd)
            return
        }
        beaconTimer?.cancel()
        beaconTimer = nil
        udpFd = fd
        running = true
        suspendedInBackground = false
        sessionGen &+= 1
        let gen = sessionGen

        let timer = DispatchSource.makeTimerSource(queue: txQueue)
        timer.schedule(
            deadline: .now() + Protocol.beaconIntervalSec,
            repeating: Protocol.beaconIntervalSec
        )
        timer.setEventHandler { [weak self] in
            self?.handleBeaconTick(gen: gen)
        }
        beaconTimer = timer
        lock.unlock()

        timer.resume()
        rxQueue.async { [weak self] in self?.receiveLoop(fd: fd, gen: gen) }
        broadcastNow()
        sendDiscoverProbe()
    }

    func suspendForBackground() {
        sendBye()

        var hadPeers = false
        var hadFiles = false
        lock.lock()
        suspendedInBackground = true
        running = false
        sessionGen &+= 1
        let oldTimer = beaconTimer
        beaconTimer = nil
        let oldFd = udpFd
        udpFd = -1
        hadPeers = !peers.isEmpty
        hadFiles = peers.values.contains { !$0.files.isEmpty }
        peers.removeAll()
        lock.unlock()

        oldTimer?.cancel()
        if oldFd >= 0 {
            Darwin.shutdown(oldFd, SHUT_RDWR)
            Darwin.close(oldFd)
        }
        if hadFiles {
            emitMergedFiles()
        }
        if hadPeers {
            emitPeerCount(0)
        }
    }

    func resumeFromBackground() {
        lock.lock()
        suspendedInBackground = false
        let alreadyRunning = running && udpFd >= 0
        lock.unlock()

        if alreadyRunning {
            pruneExpiredPeers()
            broadcastNow()
            sendDiscoverProbe()
        } else {
            start()
        }
    }

    func stop() {
        suspendForBackground()
    }

    func sendDiscoverProbe() {
        let pkt = BeaconPacket(v: 1, id: nodeId, port: nil, count: nil, totalSize: nil, bye: nil, discover: true, chatCount: nil, chatHash: nil)
        txQueue.async { [weak self] in self?.broadcastPacket(pkt) }
    }

    private func buildBeaconPacket() -> BeaconPacket {
        let stats = server.getStats()
        return BeaconPacket(
            v: 1,
            id: nodeId,
            port: server.port,
            count: stats.count,
            totalSize: stats.totalSize,
            bye: nil,
            discover: nil,
            chatCount: server.chat.count,
            chatHash: server.chat.chatHash
        )
    }

    private func currentUdpFd() -> Int32 {
        lock.lock()
        defer { lock.unlock() }
        return running ? udpFd : -1
    }

    private func isSessionActive(gen: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return running && sessionGen == gen && udpFd >= 0
    }

    func broadcastNow() {
        guard currentUdpFd() >= 0 else { return }
        let pkt = buildBeaconPacket()
        txQueue.async { [weak self] in self?.broadcastPacket(pkt) }
    }

    func sendBye() {
        guard currentUdpFd() >= 0 else { return }
        let pkt = BeaconPacket(v: 1, id: nodeId, port: nil, count: nil, totalSize: nil, bye: true, discover: nil, chatCount: nil, chatHash: nil)
        broadcastPacket(pkt)
    }

    func sendChatMessage(senderName: String, text: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let msg = server.chat.createLocalMessage(nodeId: nodeId, senderName: senderName, text: trimmed)
        server.chat.mergeMessages([msg])
        broadcastNow()

        lock.lock()
        let targets = peers.values.filter { $0.port > 0 }.map { ($0.ip, $0.port) }
        lock.unlock()

        if targets.isEmpty { return }
        guard let jsonData = try? JSONEncoder().encode(ChatSyncPayload(messages: [msg])) else { return }

        for (ip, port) in targets {
            guard let url = URL(string: "http://\(ip):\(port)/chat") else { continue }
            var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 2.5)
            req.httpMethod = "POST"
            req.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
            req.httpBody = jsonData
            URLSession.shared.dataTask(with: req).resume()
        }
    }

    private func broadcastPacket(_ pkt: BeaconPacket) {
        guard currentUdpFd() >= 0, let data = try? JSONEncoder().encode(pkt) else { return }
        for ip in Protocol.getBroadcastAddresses() {
            sendData(data, toIp: ip, port: Protocol.discoveryPort)
        }
    }

    private func sendPacket(_ pkt: BeaconPacket, toIp ip: String, port: UInt16) {
        guard currentUdpFd() >= 0, let data = try? JSONEncoder().encode(pkt) else { return }
        sendData(data, toIp: ip, port: port)
    }

    private func sendData(_ data: Data, toIp ip: String, port: UInt16) {
        let fd = currentUdpFd()
        guard fd >= 0 else { return }
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1 else { return }

        data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            _ = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.sendto(fd, base, data.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }

    private func handleBrokenUdpSocket(gen: UInt64) {
        lock.lock()
        guard running && sessionGen == gen else {
            lock.unlock()
            return
        }
        running = false
        sessionGen &+= 1
        let oldTimer = beaconTimer
        beaconTimer = nil
        let oldFd = udpFd
        udpFd = -1
        let isSuspended = suspendedInBackground
        lock.unlock()

        oldTimer?.cancel()
        if oldFd >= 0 {
            Darwin.shutdown(oldFd, SHUT_RDWR)
            Darwin.close(oldFd)
        }

        if !isSuspended {
            txQueue.asyncAfter(deadline: .now() + 0.3) { [weak self] in
                guard let self = self else { return }
                self.lock.lock()
                let shouldRestart = !self.suspendedInBackground && !self.running
                self.lock.unlock()
                if shouldRestart {
                    self.start()
                }
            }
        }
    }

    private func receiveLoop(fd: Int32, gen: UInt64) {
        var buf = [UInt8](repeating: 0, count: 4096)
        while isSessionActive(gen: gen) {
            var srcAddr = sockaddr_in()
            var addrLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &srcAddr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.recvfrom(fd, &buf, buf.count, 0, $0, &addrLen)
                }
            }
            if n <= 0 {
                let err = Darwin.errno
                if !isSessionActive(gen: gen) { break }
                if n < 0 && (err == EINTR || err == EAGAIN || err == EWOULDBLOCK) {
                    Darwin.usleep(20_000)
                    continue
                }
                handleBrokenUdpSocket(gen: gen)
                break
            }

            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            inet_ntop(AF_INET, &srcAddr.sin_addr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let senderIp = String(cString: ipBuf)
            let senderPort = UInt16(bigEndian: srcAddr.sin_port)

            let data = Data(buf[0..<n])
            guard let pkt = try? JSONDecoder().decode(BeaconPacket.self, from: data),
                  !pkt.id.isEmpty, pkt.id != nodeId else { continue }

            if pkt.discover == true {
                sendPacket(buildBeaconPacket(), toIp: senderIp, port: senderPort)
                continue
            }

            if pkt.bye == true {
                lock.lock()
                let removed = peers.removeValue(forKey: pkt.id) != nil
                let peerCount = peers.count
                lock.unlock()
                if removed {
                    emitMergedFiles()
                    emitPeerCount(peerCount)
                }
                continue
            }

            guard let httpPort = pkt.port, httpPort > 0 else { continue }
            let count = pkt.count ?? 0
            let totalSize = pkt.totalSize ?? 0
            let peerChatHash = pkt.chatHash ?? ""
            var shouldFetchFiles = false
            var filesCleared = false
            var shouldFetchChat = false
            var peerCountChanged = false
            var currentPeerCount = 0
            var generation: Int64 = 1

            lock.lock()
            if var state = peers[pkt.id] {
                state.lastSeen = Date()
                state.chatHash = peerChatHash
                if count <= 0 {
                    if !state.files.isEmpty {
                        state.files = []
                        filesCleared = true
                    }
                    state.ip = senderIp
                    state.port = httpPort
                    state.count = 0
                    state.totalSize = 0
                    state.manifestLoaded = true
                } else {
                    let changed = state.count != count || state.totalSize != totalSize || state.port != httpPort || state.ip != senderIp
                    if changed || !state.manifestLoaded {
                        state.ip = senderIp
                        state.port = httpPort
                        state.count = count
                        state.totalSize = totalSize
                        if changed {
                            state.generation += 1
                            state.manifestLoaded = false
                        }
                        shouldFetchFiles = true
                    }
                }
                generation = state.generation
                if !peerChatHash.isEmpty && peerChatHash != server.chat.chatHash && peerChatHash != state.lastFetchedChatHash {
                    state.lastFetchedChatHash = peerChatHash
                    shouldFetchChat = true
                }
                peers[pkt.id] = state
            } else {
                var state = PeerState(
                    nodeId: pkt.id,
                    ip: senderIp,
                    port: httpPort,
                    count: count,
                    totalSize: totalSize,
                    lastSeen: Date(),
                    generation: 1,
                    manifestLoaded: count <= 0,
                    chatHash: peerChatHash
                )
                if count > 0 {
                    shouldFetchFiles = true
                }
                if !peerChatHash.isEmpty && peerChatHash != server.chat.chatHash {
                    state.lastFetchedChatHash = peerChatHash
                    shouldFetchChat = true
                }
                peers[pkt.id] = state
                peerCountChanged = true
                currentPeerCount = peers.count
                generation = 1
            }
            lock.unlock()

            if peerCountChanged { emitPeerCount(currentPeerCount) }
            if filesCleared { emitMergedFiles() }
            if shouldFetchFiles {
                fetchManifest(nodeId: pkt.id, ip: senderIp, port: httpPort, generation: generation)
            }
            if shouldFetchChat {
                fetchChat(nodeId: pkt.id, ip: senderIp, port: httpPort, expectedHash: peerChatHash)
            }
        }
    }

    private func fetchManifest(nodeId: String, ip: String, port: Int, generation: Int64) {
        guard let url = URL(string: "http://\(ip):\(port)/manifest") else { return }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 4.0)
        req.httpMethod = "GET"

        URLSession.shared.dataTask(with: req) { [weak self] data, response, _ in
            guard let self = self,
                  let httpResp = response as? HTTPURLResponse,
                  httpResp.statusCode == 200,
                  let data = data,
                  let manifest = try? JSONDecoder().decode(ManifestResponse.self, from: data) else { return }

            let items = manifest.files.map {
                RemoteFileItem(nodeId: nodeId, ip: ip, port: port, fid: $0.fid, name: $0.name, size: $0.size)
            }

            var updated = false
            self.lock.lock()
            if var state = self.peers[nodeId], state.generation == generation {
                state.files = items
                state.manifestLoaded = true
                self.peers[nodeId] = state
                updated = true
            }
            self.lock.unlock()

            if updated { self.emitMergedFiles() }
        }.resume()
    }

    private func fetchChat(nodeId: String, ip: String, port: Int, expectedHash: String) {
        guard let url = URL(string: "http://\(ip):\(port)/chat") else { return }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 4.0)
        req.httpMethod = "GET"

        URLSession.shared.dataTask(with: req) { [weak self] data, response, _ in
            guard let self = self else { return }
            if let httpResp = response as? HTTPURLResponse,
               httpResp.statusCode == 200,
               let data = data,
               let payload = try? JSONDecoder().decode(ChatSyncPayload.self, from: data) {
                self.server.chat.mergeMessages(payload.messages)
            } else {
                self.lock.lock()
                if var state = self.peers[nodeId], state.lastFetchedChatHash == expectedHash {
                    state.lastFetchedChatHash = ""
                    self.peers[nodeId] = state
                }
                self.lock.unlock()
            }
        }.resume()
    }

    private func handleBeaconTick(gen: UInt64) {
        guard isSessionActive(gen: gen) else { return }
        broadcastPacket(buildBeaconPacket())
        pruneExpiredPeers()
    }

    private func pruneExpiredPeers() {
        let now = Date()
        var expired = false
        var peerCount = 0
        lock.lock()
        for key in Array(peers.keys) {
            if let p = peers[key], now.timeIntervalSince(p.lastSeen) > Protocol.peerTimeoutSec {
                peers.removeValue(forKey: key)
                expired = true
            }
        }
        peerCount = peers.count
        lock.unlock()

        if expired {
            emitMergedFiles()
            emitPeerCount(peerCount)
        }
    }

    private func emitMergedFiles() {
        lock.lock()
        let merged = peers.values
            .sorted { $0.nodeId < $1.nodeId }
            .flatMap { $0.files }
        lock.unlock()
        DispatchQueue.main.async {
            self.onRemoteFilesUpdated(merged)
        }
    }

    private func emitPeerCount(_ count: Int) {
        DispatchQueue.main.async {
            self.onPeerCountUpdated(count)
        }
    }
}
