import Foundation
import Darwin

final class HttpFileServer {
    private let lock = NSLock()
    private var entries: [String: SharedFileEntry] = [:]
    private var orderedIds: [String] = []
    let chat = ChatStore()
    private var listenFd: Int32 = -1
    private var running = false
    private var suspendedInBackground = false
    private var sessionGen: UInt64 = 0
    private var preferredPort: Int = Int(Protocol.defaultHttpPort)
    private(set) var port: Int = Int(Protocol.defaultHttpPort)
    var onPortChanged: ((Int) -> Void)?
    private let acceptQueue = DispatchQueue(label: "com.lanflash.http.accept", qos: .userInitiated)
    private let clientQueue = DispatchQueue(label: "com.lanflash.http.client", qos: .userInitiated, attributes: .concurrent)

    func start(preferredPort: Int = Int(Protocol.defaultHttpPort)) {
        lock.lock()
        if running && listenFd >= 0 {
            lock.unlock()
            return
        }
        self.preferredPort = preferredPort
        let targetPort = self.port > 0 ? self.port : preferredPort
        lock.unlock()

        var fd = bindListenSocket(port: targetPort)
        var actualPort = targetPort
        if fd < 0 && targetPort != preferredPort {
            fd = bindListenSocket(port: preferredPort)
            actualPort = preferredPort
        }
        if fd < 0 {
            fd = bindListenSocket(port: 0)
            if fd >= 0 {
                var sin = sockaddr_in()
                var len = socklen_t(MemoryLayout<sockaddr_in>.size)
                let ok = withUnsafeMutablePointer(to: &sin) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        Darwin.getsockname(fd, $0, &len)
                    }
                }
                if ok == 0 {
                    actualPort = Int(UInt16(bigEndian: sin.sin_port))
                }
            }
        }
        guard fd >= 0 else { return }

        var portChanged = false
        lock.lock()
        if running && listenFd >= 0 {
            lock.unlock()
            Darwin.close(fd)
            return
        }
        listenFd = fd
        portChanged = (port != actualPort)
        port = actualPort
        running = true
        suspendedInBackground = false
        sessionGen &+= 1
        let gen = sessionGen
        lock.unlock()

        if portChanged {
            onPortChanged?(actualPort)
        }

        acceptQueue.async { [weak self] in
            self?.acceptLoop(fd: fd, gen: gen)
        }
    }

    func suspendListening() {
        lock.lock()
        suspendedInBackground = true
        running = false
        sessionGen &+= 1
        let oldFd = listenFd
        listenFd = -1
        lock.unlock()

        if oldFd >= 0 {
            Darwin.shutdown(oldFd, SHUT_RDWR)
            Darwin.close(oldFd)
        }
    }

    func resumeListening() {
        lock.lock()
        suspendedInBackground = false
        let alreadyRunning = running && listenFd >= 0
        let target = port > 0 ? port : preferredPort
        lock.unlock()
        if !alreadyRunning {
            start(preferredPort: target)
        }
    }

    func stop() {
        suspendListening()
        clearFiles()
    }

    private func bindListenSocket(port: Int) -> Int32 {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        if fd < 0 { return -1 }

        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))

        var sin = sockaddr_in()
        sin.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        sin.sin_family = sa_family_t(AF_INET)
        sin.sin_port = UInt16(port).bigEndian
        sin.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bindRes = withUnsafePointer(to: &sin) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if bindRes != 0 || Darwin.listen(fd, 64) != 0 {
            Darwin.close(fd)
            return -1
        }
        return fd
    }

    func addFiles(urls: [URL]) {
        lock.lock()
        for url in urls {
            let accessed = url.startAccessingSecurityScopedResource()
            let values = try? url.resourceValues(forKeys: [.fileSizeKey, .nameKey, .isRegularFileKey])
            if values?.isRegularFile == false {
                if accessed { url.stopAccessingSecurityScopedResource() }
                continue
            }
            let size = Int64(values?.fileSize ?? 0)
            let name = values?.name ?? url.lastPathComponent
            if entries.values.contains(where: { $0.url == url }) {
                if accessed { url.stopAccessingSecurityScopedResource() }
                continue
            }
            let fid = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(10)).lowercased()
            let entry = SharedFileEntry(fid: fid, name: name, size: size, url: url, securityScoped: accessed)
            entries[fid] = entry
            orderedIds.append(fid)
        }
        lock.unlock()
    }

    func removeFile(fid: String) {
        lock.lock()
        if let removed = entries.removeValue(forKey: fid), removed.securityScoped {
            removed.url.stopAccessingSecurityScopedResource()
        }
        orderedIds.removeAll { $0 == fid }
        lock.unlock()
    }

    func clearFiles() {
        lock.lock()
        for entry in entries.values where entry.securityScoped {
            entry.url.stopAccessingSecurityScopedResource()
        }
        entries.removeAll()
        orderedIds.removeAll()
        lock.unlock()
    }

    func getSnapshot() -> [SharedFileEntry] {
        lock.lock()
        defer { lock.unlock() }
        return orderedIds.compactMap { entries[$0] }
    }

    func getStats() -> (count: Int, totalSize: Int64) {
        lock.lock()
        defer { lock.unlock() }
        var total: Int64 = 0
        for id in orderedIds {
            if let e = entries[id] { total += e.size }
        }
        return (orderedIds.count, total)
    }

    private func isSessionActive(gen: UInt64) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return running && sessionGen == gen && listenFd >= 0
    }

    private func handleBrokenListenSocket(gen: UInt64) {
        lock.lock()
        guard running && sessionGen == gen else {
            lock.unlock()
            return
        }
        running = false
        sessionGen &+= 1
        let oldFd = listenFd
        listenFd = -1
        let isSuspended = suspendedInBackground
        let targetPort = port > 0 ? port : preferredPort
        lock.unlock()

        if oldFd >= 0 {
            Darwin.shutdown(oldFd, SHUT_RDWR)
            Darwin.close(oldFd)
        }

        if !isSuspended {
            acceptQueue.asyncAfter(deadline: .now() + 0.3) { [weak self] in
                guard let self = self else { return }
                self.lock.lock()
                let shouldRestart = !self.suspendedInBackground && !self.running
                self.lock.unlock()
                if shouldRestart {
                    self.start(preferredPort: targetPort)
                }
            }
        }
    }

    private func acceptLoop(fd: Int32, gen: UInt64) {
        while isSessionActive(gen: gen) {
            var addr = sockaddr_in()
            var len = socklen_t(MemoryLayout<sockaddr_in>.size)
            let clientFd = withUnsafeMutablePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.accept(fd, $0, &len)
                }
            }
            if clientFd < 0 {
                let err = Darwin.errno
                if !isSessionActive(gen: gen) { break }
                if err == EINTR || err == EAGAIN || err == EWOULDBLOCK {
                    Darwin.usleep(10_000)
                    continue
                }
                handleBrokenListenSocket(gen: gen)
                break
            }
            var yes: Int32 = 1
            setsockopt(clientFd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
            var nodelay: Int32 = 1
            setsockopt(clientFd, IPPROTO_TCP, TCP_NODELAY, &nodelay, socklen_t(MemoryLayout<Int32>.size))
            var sndbuf = Protocol.socketBufferSize
            setsockopt(clientFd, SOL_SOCKET, SO_SNDBUF, &sndbuf, socklen_t(MemoryLayout<Int32>.size))
            var tv = timeval(tv_sec: 15, tv_usec: 0)
            setsockopt(clientFd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
            setsockopt(clientFd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            clientQueue.async { [weak self] in
                self?.handleClient(fd: clientFd)
            }
        }
    }

    private func handleClient(fd: Int32) {
        defer { Darwin.close(fd) }
        guard let (requestText, leftover) = readHttpHeaderAndLeftover(fd: fd) else { return }
        let lines = requestText.components(separatedBy: "\r\n")
        guard let requestLine = lines.first else { return }
        let parts = requestLine.split(separator: " ")
        guard parts.count >= 2 else { return }

        let method = String(parts[0]).uppercased()
        let rawPath = String(parts[1])
        let path = rawPath.split(separator: "?").first.map(String.init) ?? rawPath

        var contentLength = 0
        for line in lines.dropFirst() {
            if line.lowercased().hasPrefix("content-length:") {
                contentLength = Int(line.dropFirst(15).trimmingCharacters(in: .whitespaces)) ?? 0
            }
        }

        if (method == "GET" || method == "HEAD") && path == "/manifest" {
            let list = getSnapshot().map { SharedFileDto(fid: $0.fid, name: $0.name, size: $0.size) }
            let resp = ManifestResponse(files: list)
            let jsonData = (try? JSONEncoder().encode(resp)) ?? Data("{\"files\":[]}".utf8)
            let header = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: \(jsonData.count)\r\nConnection: close\r\n\r\n"
            sendAll(fd: fd, data: Data(header.utf8))
            if method == "GET" {
                sendAll(fd: fd, data: jsonData)
            }
            return
        }

        if (method == "GET" || method == "HEAD") && path == "/chat" {
            let resp = ChatSyncPayload(messages: chat.getSnapshot())
            let jsonData = (try? JSONEncoder().encode(resp)) ?? Data("{\"messages\":[]}".utf8)
            let header = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: \(jsonData.count)\r\nConnection: close\r\n\r\n"
            sendAll(fd: fd, data: Data(header.utf8))
            if method == "GET" {
                sendAll(fd: fd, data: jsonData)
            }
            return
        }

        if method == "POST" && path == "/chat" {
            let bodyData = readBody(fd: fd, leftover: leftover, contentLength: contentLength)
            if let payload = try? JSONDecoder().decode(ChatSyncPayload.self, from: bodyData) {
                chat.mergeMessages(payload.messages)
            }
            let okData = Data("{\"ok\":true}".utf8)
            let header = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: \(okData.count)\r\nConnection: close\r\n\r\n"
            sendAll(fd: fd, data: Data(header.utf8))
            sendAll(fd: fd, data: okData)
            return
        }

        if (method == "GET" || method == "HEAD") && path.hasPrefix("/file/") {
            let fid = String(path.dropFirst(6))
            lock.lock()
            let entry = entries[fid]
            lock.unlock()

            guard let file = entry else {
                sendSimple(fd: fd, status: "404 Not Found", body: "Not Found")
                return
            }

            var rangeHeader: String?
            for line in lines.dropFirst() {
                if line.lowercased().hasPrefix("range:") {
                    rangeHeader = line.dropFirst(6).trimmingCharacters(in: .whitespaces)
                    break
                }
            }

            let totalSize = file.size
            var start: Int64 = 0
            var end: Int64 = totalSize > 0 ? totalSize - 1 : -1
            var isPartial = false

            if let rh = rangeHeader, rh.lowercased().hasPrefix("bytes="), totalSize > 0 {
                let spec = String(rh.dropFirst(6))
                let bounds = spec.split(separator: "-", omittingEmptySubsequences: false)
                if bounds.count == 2 {
                    let sStr = String(bounds[0]).trimmingCharacters(in: .whitespaces)
                    let eStr = String(bounds[1]).trimmingCharacters(in: .whitespaces)
                    if sStr.isEmpty {
                        if let suffix = Int64(eStr), suffix > 0 {
                            start = max(0, totalSize - suffix)
                            end = totalSize - 1
                            isPartial = true
                        }
                    } else if let s = Int64(sStr) {
                        start = s
                        end = eStr.isEmpty ? (totalSize - 1) : min(totalSize - 1, Int64(eStr) ?? (totalSize - 1))
                        isPartial = true
                    }
                }
            }

            if totalSize > 0 && (start < 0 || start >= totalSize || end < start) {
                let h = "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */\(totalSize)\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                sendAll(fd: fd, data: Data(h.utf8))
                return
            }

            let contentLen: Int64 = totalSize == 0 ? 0 : (end - start + 1)
            var header = isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n"
            header += "Content-Type: application/octet-stream\r\n"
            header += "Accept-Ranges: bytes\r\n"
            if isPartial {
                header += "Content-Range: bytes \(start)-\(end)/\(totalSize)\r\n"
            }
            header += "Content-Length: \(contentLen)\r\nConnection: close\r\n\r\n"
            guard sendAll(fd: fd, data: Data(header.utf8)) else { return }

            if method == "HEAD" || contentLen == 0 { return }

            guard let fh = try? FileHandle(forReadingFrom: file.url) else { return }
            defer { try? fh.close() }
            try? fh.seek(toOffset: UInt64(start))

            var remaining = contentLen
            while remaining > 0 && running {
                let toRead = Int(min(Int64(Protocol.streamBufferSize), remaining))
                guard let chunk = try? fh.read(upToCount: toRead), !chunk.isEmpty else { break }
                if !sendAll(fd: fd, data: chunk) { break }
                remaining -= Int64(chunk.count)
            }
            return
        }

        sendSimple(fd: fd, status: "404 Not Found", body: "Not Found")
    }

    private func readHttpHeaderAndLeftover(fd: Int32) -> (String, Data)? {
        var buffer = Data()
        var temp = [UInt8](repeating: 0, count: 4096)
        let marker = Data("\r\n\r\n".utf8)
        while buffer.count < 16384 {
            let n = Darwin.recv(fd, &temp, temp.count, 0)
            if n <= 0 { break }
            buffer.append(temp, count: n)
            if let range = buffer.range(of: marker) {
                let headerStr = String(data: buffer.subdata(in: 0..<range.lowerBound), encoding: .utf8) ?? ""
                let leftover = buffer.subdata(in: range.upperBound..<buffer.count)
                return (headerStr, leftover)
            }
        }
        return nil
    }

    private func readBody(fd: Int32, leftover: Data, contentLength: Int) -> Data {
        if contentLength <= 0 || contentLength > 16 * 1024 * 1024 { return Data() }
        var body = Data()
        if leftover.count > 0 {
            let take = min(contentLength, leftover.count)
            body.append(leftover.prefix(take))
        }
        var temp = [UInt8](repeating: 0, count: 4096)
        while body.count < contentLength {
            let remaining = contentLength - body.count
            let toRead = min(temp.count, remaining)
            let n = Darwin.recv(fd, &temp, toRead, 0)
            if n <= 0 { break }
            body.append(temp, count: n)
        }
        return body
    }

    private func sendSimple(fd: Int32, status: String, body: String) {
        let bodyData = Data(body.utf8)
        let h = "HTTP/1.1 \(status)\r\nContent-Type: text/plain\r\nContent-Length: \(bodyData.count)\r\nConnection: close\r\n\r\n"
        sendAll(fd: fd, data: Data(h.utf8))
        sendAll(fd: fd, data: bodyData)
    }

    @discardableResult
    private func sendAll(fd: Int32, data: Data) -> Bool {
        return data.withUnsafeBytes { rawBuf -> Bool in
            guard let base = rawBuf.baseAddress else { return true }
            var sent = 0
            while sent < data.count {
                let n = Darwin.send(fd, base.advanced(by: sent), data.count - sent, 0)
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
    }
}
