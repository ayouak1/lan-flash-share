import Foundation
import Darwin

final class DownloadCancellationToken {
    private let lock = NSLock()
    private var cancelled = false
    private var activeFds = Set<Int32>()

    var isCancelled: Bool {
        lock.lock()
        defer { lock.unlock() }
        return cancelled
    }

    func register(fd: Int32) {
        lock.lock()
        let alreadyCancelled = cancelled
        if !alreadyCancelled {
            activeFds.insert(fd)
        }
        lock.unlock()
        if alreadyCancelled {
            Darwin.close(fd)
        }
    }

    func unregister(fd: Int32) {
        lock.lock()
        activeFds.remove(fd)
        lock.unlock()
    }

    func cancel() {
        lock.lock()
        cancelled = true
        let fds = Array(activeFds)
        activeFds.removeAll()
        lock.unlock()
        for fd in fds {
            Darwin.shutdown(fd, SHUT_RDWR)
            Darwin.close(fd)
        }
    }
}

enum MultiDownloader {
    static func sanitizeFileName(_ name: String) -> String {
        let base = URL(fileURLWithPath: name).lastPathComponent
        let invalid = CharacterSet(charactersIn: "\\/:*?\"<>|\0")
        let cleaned = base.unicodeScalars.map { invalid.contains($0) ? "_" : String($0) }.joined()
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if cleaned.isEmpty || cleaned == "." || cleaned == ".." {
            return "file_\(Int(Date().timeIntervalSince1970))"
        }
        return cleaned
    }

    private static let customDirBookmarkKey = "customDownloadDirBookmark"

    static func saveCustomDownloadDirectory(_ url: URL) {
        let accessed = url.startAccessingSecurityScopedResource()
        defer { if accessed { url.stopAccessingSecurityScopedResource() } }
        if let data = try? url.bookmarkData(options: [], includingResourceValuesForKeys: nil, relativeTo: nil) {
            UserDefaults.standard.set(data, forKey: customDirBookmarkKey)
        }
    }

    static func clearCustomDownloadDirectory() {
        UserDefaults.standard.removeObject(forKey: customDirBookmarkKey)
    }

    static func currentDownloadFolderName() -> String {
        if let data = UserDefaults.standard.data(forKey: customDirBookmarkKey) {
            var stale = false
            if let url = try? URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale) {
                return url.lastPathComponent
            }
        }
        return "「文件」App / LanShare"
    }

    static func downloadsDirectoryAccess() throws -> (url: URL, scoped: Bool) {
        if let data = UserDefaults.standard.data(forKey: customDirBookmarkKey) {
            var stale = false
            if let url = try? URL(resolvingBookmarkData: data, options: [], relativeTo: nil, bookmarkDataIsStale: &stale) {
                let scoped = url.startAccessingSecurityScopedResource()
                if FileManager.default.fileExists(atPath: url.path) {
                    return (url, scoped)
                }
                if scoped { url.stopAccessingSecurityScopedResource() }
            }
        }
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first!
        let dir = docs.appendingPathComponent("LanShare", isDirectory: true)
        if !FileManager.default.fileExists(atPath: dir.path) {
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        }
        return (dir, false)
    }

    static func uniqueDestinationURL(in dir: URL, fileName: String) -> URL {
        let safe = sanitizeFileName(fileName)
        var candidate = dir.appendingPathComponent(safe)
        if !FileManager.default.fileExists(atPath: candidate.path) {
            return candidate
        }
        let stem = candidate.deletingPathExtension().lastPathComponent
        let ext = candidate.pathExtension
        var idx = 1
        while FileManager.default.fileExists(atPath: candidate.path) {
            let nextName = ext.isEmpty ? "\(stem) (\(idx))" : "\(stem) (\(idx)).\(ext)"
            candidate = dir.appendingPathComponent(nextName)
            idx += 1
        }
        return candidate
    }

    static func downloadFile(
        item: RemoteFileItem,
        token: DownloadCancellationToken,
        onProgress: @escaping (_ done: Int64, _ total: Int64, _ speedBytesPerSec: Double) -> Void
    ) throws -> URL {
        let access = try downloadsDirectoryAccess()
        let dir = access.url
        defer {
            if access.scoped { dir.stopAccessingSecurityScopedResource() }
        }
        let destURL = uniqueDestinationURL(in: dir, fileName: item.name)
        let partURL = dir.appendingPathComponent(".\(destURL.lastPathComponent).part.\(UUID().uuidString.prefix(6))")

        let totalSize = item.size
        if totalSize <= 0 {
            FileManager.default.createFile(atPath: destURL.path, contents: Data())
            onProgress(0, 0, 0)
            return destURL
        }

        let fd = Darwin.open(partURL.path, O_RDWR | O_CREAT | O_TRUNC, S_IRUSR | S_IWUSR | S_IRGRP | S_IROTH)
        guard fd >= 0 else {
            throw NSError(domain: "LanFlashShare", code: 1, userInfo: [NSLocalizedDescriptionKey: "无法创建临时文件"])
        }

        var cleanupPart = true
        defer {
            Darwin.close(fd)
            if cleanupPart {
                try? FileManager.default.removeItem(at: partURL)
            }
        }

        if ftruncate(fd, off_t(totalSize)) != 0 {
            throw NSError(domain: "LanFlashShare", code: 2, userInfo: [NSLocalizedDescriptionKey: "磁盘空间不足"])
        }

        let connCount = totalSize >= Protocol.parallelThresholdBytes
            ? Int(min(Int64(Protocol.parallelConnections), max(1, totalSize / (512 * 1024))))
            : 1

        let chunkSize = totalSize / Int64(connCount)
        let progressLock = NSLock()
        var downloadedBytes: Int64 = 0
        var firstError: Error?
        let startTime = CFAbsoluteTimeGetCurrent()
        var lastEmitTime = startTime

        let group = DispatchGroup()
        let queue = DispatchQueue(label: "com.lanflash.dl", qos: .userInitiated, attributes: .concurrent)

        for i in 0..<connCount {
            let rangeStart = Int64(i) * chunkSize
            let rangeEnd = (i == connCount - 1) ? (totalSize - 1) : (rangeStart + chunkSize - 1)
            group.enter()
            queue.async {
                defer { group.leave() }
                do {
                    try downloadRange(
                        ip: item.ip,
                        port: item.port,
                        fid: item.fid,
                        start: rangeStart,
                        end: rangeEnd,
                        fileFd: fd,
                        token: token
                    ) { delta in
                        progressLock.lock()
                        downloadedBytes += delta
                        let now = CFAbsoluteTimeGetCurrent()
                        if now - lastEmitTime >= 0.1 || downloadedBytes >= totalSize {
                            lastEmitTime = now
                            let elapsed = max(0.001, now - startTime)
                            let speed = Double(downloadedBytes) / elapsed
                            let snapDone = downloadedBytes
                            progressLock.unlock()
                            onProgress(snapDone, totalSize, speed)
                        } else {
                            progressLock.unlock()
                        }
                    }
                } catch {
                    progressLock.lock()
                    if firstError == nil { firstError = error }
                    progressLock.unlock()
                    token.cancel()
                }
            }
        }

        group.wait()

        if token.isCancelled {
            throw CancellationError()
        }
        if let err = firstError {
            throw err
        }

        Darwin.fsync(fd)
        try FileManager.default.moveItem(at: partURL, to: destURL)
        cleanupPart = false

        let elapsed = max(0.001, CFAbsoluteTimeGetCurrent() - startTime)
        onProgress(totalSize, totalSize, Double(totalSize) / elapsed)
        return destURL
    }

    private static func downloadRange(
        ip: String,
        port: Int,
        fid: String,
        start: Int64,
        end: Int64,
        fileFd: Int32,
        token: DownloadCancellationToken,
        onBytes: (Int64) -> Void
    ) throws {
        if token.isCancelled { throw CancellationError() }

        let sock = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard sock >= 0 else {
            throw NSError(domain: "LanFlashShare", code: 3, userInfo: [NSLocalizedDescriptionKey: "Socket 创建失败"])
        }
        token.register(fd: sock)
        defer {
            token.unregister(fd: sock)
            Darwin.close(sock)
        }

        var yes: Int32 = 1
        setsockopt(sock, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
        var nodelay: Int32 = 1
        setsockopt(sock, IPPROTO_TCP, TCP_NODELAY, &nodelay, socklen_t(MemoryLayout<Int32>.size))
        var rcvbuf = Protocol.socketBufferSize
        setsockopt(sock, SOL_SOCKET, SO_RCVBUF, &rcvbuf, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: 15, tv_usec: 0)
        setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(sock, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var sin = sockaddr_in()
        sin.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        sin.sin_family = sa_family_t(AF_INET)
        sin.sin_port = UInt16(port).bigEndian
        guard inet_pton(AF_INET, ip, &sin.sin_addr) == 1 else {
            throw NSError(domain: "LanFlashShare", code: 4, userInfo: [NSLocalizedDescriptionKey: "无效 IP: \(ip)"])
        }

        let connRes = withUnsafePointer(to: &sin) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(sock, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard connRes == 0 else {
            if token.isCancelled { throw CancellationError() }
            throw NSError(domain: "LanFlashShare", code: 5, userInfo: [NSLocalizedDescriptionKey: "连接 \(ip):\(port) 失败"])
        }

        let req = "GET /file/\(fid) HTTP/1.1\r\nHost: \(ip):\(port)\r\nRange: bytes=\(start)-\(end)\r\nConnection: close\r\n\r\n"
        let reqData = Data(req.utf8)
        let sentOk = reqData.withUnsafeBytes { rawBuf -> Bool in
            guard let base = rawBuf.baseAddress else { return false }
            var sent = 0
            while sent < reqData.count {
                let n = Darwin.send(sock, base.advanced(by: sent), reqData.count - sent, 0)
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
        guard sentOk else {
            throw NSError(domain: "LanFlashShare", code: 6, userInfo: [NSLocalizedDescriptionKey: "发送请求失败"])
        }

        // Read HTTP response headers
        var headerBuf = Data()
        var recvBuf = [UInt8](repeating: 0, count: Protocol.streamBufferSize)
        let marker = Data("\r\n\r\n".utf8)
        var bodyStartInBuf: Data?

        while headerBuf.count < 32768 {
            if token.isCancelled { throw CancellationError() }
            let n = Darwin.recv(sock, &recvBuf, min(8192, recvBuf.count), 0)
            if n <= 0 { break }
            headerBuf.append(recvBuf, count: n)
            if let range = headerBuf.range(of: marker) {
                if range.upperBound < headerBuf.count {
                    bodyStartInBuf = headerBuf.subdata(in: range.upperBound..<headerBuf.count)
                }
                headerBuf = headerBuf.subdata(in: 0..<range.lowerBound)
                break
            }
        }

        guard let headerText = String(data: headerBuf, encoding: .utf8),
              let statusLine = headerText.components(separatedBy: "\r\n").first else {
            if token.isCancelled { throw CancellationError() }
            throw NSError(domain: "LanFlashShare", code: 7, userInfo: [NSLocalizedDescriptionKey: "响应头无效"])
        }

        let is206 = statusLine.contains(" 206 ")
        let is200 = statusLine.contains(" 200 ")
        if start > 0 && !is206 {
            throw NSError(domain: "LanFlashShare", code: 8, userInfo: [NSLocalizedDescriptionKey: "分段请求被拒绝 (\(statusLine))"])
        }
        if !is206 && !is200 {
            throw NSError(domain: "LanFlashShare", code: 9, userInfo: [NSLocalizedDescriptionKey: "HTTP 错误: \(statusLine)"])
        }

        var writeOffset = start
        let expected = end - start + 1
        var received: Int64 = 0

        if let initial = bodyStartInBuf, !initial.isEmpty {
            let take = Int(min(Int64(initial.count), expected - received))
            if take > 0 {
                try writeAtOffset(fd: fileFd, data: initial, count: take, offset: writeOffset)
                writeOffset += Int64(take)
                received += Int64(take)
                onBytes(Int64(take))
            }
        }

        while received < expected {
            if token.isCancelled { throw CancellationError() }
            let toRead = Int(min(Int64(recvBuf.count), expected - received))
            let n = Darwin.recv(sock, &recvBuf, toRead, 0)
            if n <= 0 { break }
            try recvBuf.withUnsafeBytes { rawBuf in
                guard let base = rawBuf.baseAddress else { return }
                var written = 0
                while written < n {
                    let w = Darwin.pwrite(fileFd, base.advanced(by: written), n - written, off_t(writeOffset + Int64(written)))
                    if w <= 0 {
                        throw NSError(domain: "LanFlashShare", code: 10, userInfo: [NSLocalizedDescriptionKey: "写入文件失败"])
                    }
                    written += w
                }
            }
            writeOffset += Int64(n)
            received += Int64(n)
            onBytes(Int64(n))
        }

        if received < expected {
            if token.isCancelled { throw CancellationError() }
            throw NSError(domain: "LanFlashShare", code: 11, userInfo: [NSLocalizedDescriptionKey: "连接提前断开 (\(received)/\(expected))"])
        }
    }

    private static func writeAtOffset(fd: Int32, data: Data, count: Int, offset: Int64) throws {
        try data.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            var written = 0
            while written < count {
                let w = Darwin.pwrite(fd, base.advanced(by: written), count - written, off_t(offset + Int64(written)))
                if w <= 0 {
                    throw NSError(domain: "LanFlashShare", code: 10, userInfo: [NSLocalizedDescriptionKey: "写入文件失败"])
                }
                written += w
            }
        }
    }
}
