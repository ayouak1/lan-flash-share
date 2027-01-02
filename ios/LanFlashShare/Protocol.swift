import Foundation
import Darwin

enum Protocol {
    static let discoveryPort: UInt16 = 45678
    static let defaultHttpPort: UInt16 = 45679
    static let beaconIntervalSec: TimeInterval = 1.5
    static let peerTimeoutSec: TimeInterval = 5.5
    static let parallelThresholdBytes: Int64 = 2 * 1024 * 1024 // 2 MB
    static let parallelConnections: Int = 6
    static let streamBufferSize: Int = 1024 * 1024 // 1 MB
    static let socketBufferSize: Int32 = 2 * 1024 * 1024 // 2 MB

    static func generateNodeId() -> String {
        String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(8)).lowercased()
    }

    static func isImageFile(_ name: String) -> Bool {
        let lower = name.lowercased()
        return lower.hasSuffix(".jpg") || lower.hasSuffix(".jpeg") ||
            lower.hasSuffix(".png") || lower.hasSuffix(".gif") ||
            lower.hasSuffix(".webp") || lower.hasSuffix(".bmp") ||
            lower.hasSuffix(".heic") || lower.hasSuffix(".heif")
    }

    static func formatSize(_ bytes: Int64) -> String {
        if bytes < 0 { return "0 B" }
        let units = ["B", "KB", "MB", "GB", "TB"]
        var size = Double(bytes)
        var unit = 0
        while size >= 1024.0 && unit < units.count - 1 {
            size /= 1024.0
            unit += 1
        }
        if unit == 0 { return "\(bytes) B" }
        return String(format: "%.2f %@", size, units[unit])
    }

    static func formatSpeed(_ bytesPerSec: Double) -> String {
        if bytesPerSec <= 0 { return "0 MB/s" }
        if bytesPerSec >= 1024.0 * 1024.0 * 1024.0 {
            return String(format: "%.2f GB/s", bytesPerSec / (1024.0 * 1024.0 * 1024.0))
        }
        if bytesPerSec >= 1024.0 * 1024.0 {
            return String(format: "%.1f MB/s", bytesPerSec / (1024.0 * 1024.0))
        }
        if bytesPerSec >= 1024.0 {
            return String(format: "%.1f KB/s", bytesPerSec / 1024.0)
        }
        return String(format: "%.0f B/s", bytesPerSec)
    }

    static func getBroadcastAddresses() -> [String] {
        var result: [String] = []
        var seen = Set<String>()

        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        if getifaddrs(&ifaddr) == 0, let firstAddr = ifaddr {
            var ptr: UnsafeMutablePointer<ifaddrs>? = firstAddr
            while let current = ptr {
                let flags = Int32(current.pointee.ifa_flags)
                let isUp = (flags & IFF_UP) != 0
                let isLoopback = (flags & IFF_LOOPBACK) != 0
                let supportsBroadcast = (flags & IFF_BROADCAST) != 0
                let isPointToPoint = (flags & IFF_POINTOPOINT) != 0
                if isUp && !isLoopback && supportsBroadcast && !isPointToPoint,
                   let addr = current.pointee.ifa_addr,
                   Int(addr.pointee.sa_len) >= MemoryLayout<sockaddr_in>.size,
                   addr.pointee.sa_family == UInt8(AF_INET) {
                    var sinAddr = sockaddr_in()
                    memcpy(&sinAddr, addr, MemoryLayout<sockaddr_in>.size)

                    var bcastAddr: in_addr?
                    if let dst = current.pointee.ifa_dstaddr,
                       Int(dst.pointee.sa_len) >= MemoryLayout<sockaddr_in>.size,
                       dst.pointee.sa_family == UInt8(AF_INET) {
                        var sinDst = sockaddr_in()
                        memcpy(&sinDst, dst, MemoryLayout<sockaddr_in>.size)
                        if sinDst.sin_addr.s_addr != 0 {
                            bcastAddr = sinDst.sin_addr
                        }
                    }
                    if bcastAddr == nil,
                       let mask = current.pointee.ifa_netmask,
                       Int(mask.pointee.sa_len) >= MemoryLayout<sockaddr_in>.size,
                       mask.pointee.sa_family == UInt8(AF_INET) {
                        var sinMask = sockaddr_in()
                        memcpy(&sinMask, mask, MemoryLayout<sockaddr_in>.size)
                        let ip = sinAddr.sin_addr.s_addr
                        let netmask = sinMask.sin_addr.s_addr
                        bcastAddr = in_addr(s_addr: ip | (~netmask))
                    }

                    if var inAddr = bcastAddr {
                        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                        if inet_ntop(AF_INET, &inAddr, &buf, socklen_t(INET_ADDRSTRLEN)) != nil {
                            let str = String(cString: buf)
                            if seen.insert(str).inserted {
                                result.append(str)
                            }
                        }
                    }
                }
                ptr = current.pointee.ifa_next
            }
            freeifaddrs(ifaddr)
        }

        if seen.insert("255.255.255.255").inserted {
            result.append("255.255.255.255")
        }
        return result
    }
}

struct BeaconPacket: Codable {
    let v: Int
    let id: String
    var port: Int?
    var count: Int?
    var totalSize: Int64?
    var bye: Bool?
    var discover: Bool?
    var chatCount: Int?
    var chatHash: String?
}

struct SharedFileDto: Codable {
    let fid: String
    let name: String
    let size: Int64
}

struct ManifestResponse: Codable {
    let files: [SharedFileDto]
}

struct ChatMessage: Codable, Identifiable, Hashable {
    let id: String
    let senderId: String
    let senderName: String
    let text: String
    let ts: Int64
}

struct ChatSyncPayload: Codable {
    let messages: [ChatMessage]
}

final class ChatStore {
    private let lock = NSLock()
    private var byId: [String: ChatMessage] = [:]
    private var sorted: [ChatMessage] = []
    private var seq: Int64 = 0
    private var _chatHash: String = ""
    var onChanged: (([ChatMessage]) -> Void)?

    var count: Int {
        lock.lock()
        defer { lock.unlock() }
        return sorted.count
    }

    var chatHash: String {
        lock.lock()
        defer { lock.unlock() }
        return _chatHash
    }

    func getSnapshot() -> [ChatMessage] {
        lock.lock()
        defer { lock.unlock() }
        return sorted
    }

    func createLocalMessage(nodeId: String, senderName: String, text: String) -> ChatMessage {
        let ts = Int64(Date().timeIntervalSince1970 * 1000.0)
        lock.lock()
        seq += 1
        let s = seq
        lock.unlock()
        let trimmedName = senderName.trimmingCharacters(in: .whitespacesAndNewlines)
        let safeName = trimmedName.isEmpty
            ? "匿名-\(String(nodeId.prefix(4)))"
            : trimmedName
        return ChatMessage(
            id: "\(nodeId)-\(ts)-\(s)",
            senderId: nodeId,
            senderName: safeName,
            text: text,
            ts: ts
        )
    }

    @discardableResult
    func mergeMessages(_ incoming: [ChatMessage]) -> Bool {
        if incoming.isEmpty { return false }
        var added = false
        var snapshot: [ChatMessage]?

        lock.lock()
        for msg in incoming {
            if msg.id.isEmpty { continue }
            if byId[msg.id] != nil { continue }
            byId[msg.id] = msg
            sorted.append(msg)
            added = true
        }
        if added {
            sorted.sort { a, b in
                if a.ts != b.ts { return a.ts < b.ts }
                return a.id < b.id
            }
            _chatHash = Self.computeHash(sorted)
            snapshot = sorted
        }
        lock.unlock()

        if added, let snap = snapshot {
            onChanged?(snap)
        }
        return added
    }

    private static func computeHash(_ list: [ChatMessage]) -> String {
        if list.isEmpty { return "" }
        var hash: UInt64 = 14695981039346656037
        let prime: UInt64 = 1099511628211
        for (i, msg) in list.enumerated() {
            if i > 0 {
                hash ^= 10
                hash = hash &* prime
            }
            for b in msg.id.utf8 {
                hash ^= UInt64(b)
                hash = hash &* prime
            }
        }
        return String(format: "%016llx", hash)
    }
}

struct SharedFileEntry: Identifiable, Hashable {
    var id: String { fid }
    let fid: String
    let name: String
    let size: Int64
    let url: URL
    let securityScoped: Bool
}

struct RemoteFileItem: Identifiable, Hashable {
    var id: String { "\(nodeId):\(fid)" }
    let nodeId: String
    let ip: String
    let port: Int
    let fid: String
    let name: String
    let size: Int64
}
