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
        var files: [RemoteFileItem] = []
    }

    let nodeId: String = Protocol.generateNodeId()
    private let server: HttpFileServer
    private let onRemoteFilesUpdated: ([RemoteFileItem]) -> Void

    private let lock = NSLock()
    private var peers: [String: PeerState] = [:]
    private var udpFd: Int32 = -1
    private var running = false
    private let rxQueue = DispatchQueue(label: "com.lanflash.udp.rx", qos: .userInitiated)
    private let txQueue = DispatchQueue(label: "com.lanflash.udp.tx", qos: .utility)

    init(server: HttpFileServer, onRemoteFilesUpdated: @escaping ([RemoteFileItem]) -> Void) {
        self.server = server
        self.onRemoteFilesUpdated = onRemoteFilesUpdated
    }

    func start() {
        if running { return }
        let fd = Darwin.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return }

        var yes: Int32 = 1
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

        udpFd = fd
        running = true

        rxQueue.async { [weak self] in self?.receiveLoop() }
        txQueue.async { [weak self] in self?.beaconAndExpiryLoop() }
        sendDiscoverProbe()
    }

    func stop() {
        sendBye()
        running = false
        if udpFd >= 0 {
            Darwin.close(udpFd)
            udpFd = -1
        }
    }

    func sendDiscoverProbe() {
        let pkt = BeaconPacket(v: 1, id: nodeId, port: nil, count: nil, totalSize: nil, bye: nil, discover: true)
        txQueue.async { [weak self] in self?.broadcastPacket(pkt) }
    }

    func broadcastNow() {
        let stats = server.getStats()
        if stats.count <= 0 { return }
        let pkt = BeaconPacket(v: 1, id: nodeId, port: server.port, count: stats.count, totalSize: stats.totalSize, bye: nil, discover: nil)
        txQueue.async { [weak self] in self?.broadcastPacket(pkt) }
    }

    func sendBye() {
        guard udpFd >= 0 else { return }
        let pkt = BeaconPacket(v: 1, id: nodeId, port: nil, count: nil, totalSize: nil, bye: true, discover: nil)
        broadcastPacket(pkt)
    }

    private func broadcastPacket(_ pkt: BeaconPacket) {
        guard udpFd >= 0, let data = try? JSONEncoder().encode(pkt) else { return }
        for ip in Protocol.getBroadcastAddresses() {
            sendData(data, toIp: ip, port: Protocol.discoveryPort)
        }
    }

    private func sendPacket(_ pkt: BeaconPacket, toIp ip: String, port: UInt16) {
        guard udpFd >= 0, let data = try? JSONEncoder().encode(pkt) else { return }
        sendData(data, toIp: ip, port: port)
    }

    private func sendData(_ data: Data, toIp ip: String, port: UInt16) {
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &addr.sin_addr) == 1 else { return }

        data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            _ = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.sendto(udpFd, base, data.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
        }
    }

    private func receiveLoop() {
        var buf = [UInt8](repeating: 0, count: 4096)
        while running && udpFd >= 0 {
            var srcAddr = sockaddr_in()
            var addrLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &srcAddr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.recvfrom(udpFd, &buf, buf.count, 0, $0, &addrLen)
                }
            }
            if n <= 0 { continue }

            var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            inet_ntop(AF_INET, &srcAddr.sin_addr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
            let senderIp = String(cString: ipBuf)
            let senderPort = UInt16(bigEndian: srcAddr.sin_port)

            let data = Data(buf[0..<n])
            guard let pkt = try? JSONDecoder().decode(BeaconPacket.self, from: data),
                  !pkt.id.isEmpty, pkt.id != nodeId else { continue }

            if pkt.discover == true {
                let stats = server.getStats()
                if stats.count > 0 {
                    let reply = BeaconPacket(v: 1, id: nodeId, port: server.port, count: stats.count, totalSize: stats.totalSize, bye: nil, discover: nil)
                    sendPacket(reply, toIp: senderIp, port: senderPort)
                }
                continue
            }

            if pkt.bye == true || (pkt.count ?? 0) <= 0 {
                lock.lock()
                let removed = peers.removeValue(forKey: pkt.id) != nil
                lock.unlock()
                if removed { emitMergedFiles() }
                continue
            }

            let count = pkt.count ?? 0
            let totalSize = pkt.totalSize ?? 0
            let httpPort = pkt.port ?? Int(Protocol.defaultHttpPort)
            var shouldFetch = false
            var generation: Int64 = 1

            lock.lock()
            if var state = peers[pkt.id] {
                let changed = state.count != count || state.totalSize != totalSize || state.port != httpPort || state.ip != senderIp
                state.lastSeen = Date()
                if changed || !state.manifestLoaded {
                    state.ip = senderIp
                    state.port = httpPort
                    state.count = count
                    state.totalSize = totalSize
                    if changed {
                        state.generation += 1
                        state.manifestLoaded = false
                    }
                    shouldFetch = true
                }
                generation = state.generation
                peers[pkt.id] = state
            } else {
                let state = PeerState(nodeId: pkt.id, ip: senderIp, port: httpPort, count: count, totalSize: totalSize, lastSeen: Date())
                peers[pkt.id] = state
                shouldFetch = true
                generation = 1
            }
            lock.unlock()

            if shouldFetch {
                fetchManifest(nodeId: pkt.id, ip: senderIp, port: httpPort, generation: generation)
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

    private func beaconAndExpiryLoop() {
        while running {
            Thread.sleep(forTimeInterval: Protocol.beaconIntervalSec)
            if !running { break }

            let stats = server.getStats()
            if stats.count > 0 {
                let pkt = BeaconPacket(v: 1, id: nodeId, port: server.port, count: stats.count, totalSize: stats.totalSize, bye: nil, discover: nil)
                broadcastPacket(pkt)
            }

            let now = Date()
            var expired = false
            lock.lock()
            for key in Array(peers.keys) {
                if let p = peers[key], now.timeIntervalSince(p.lastSeen) > Protocol.peerTimeoutSec {
                    peers.removeValue(forKey: key)
                    expired = true
                }
            }
            lock.unlock()

            if expired { emitMergedFiles() }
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
}
