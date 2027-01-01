package com.lanflash.share

import android.net.Uri
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.util.UUID

object Protocol {
    const val DISCOVERY_PORT = 45678
    const val DEFAULT_HTTP_PORT = 45679
    const val BEACON_INTERVAL_MS = 1500L
    const val PEER_TIMEOUT_MS = 5500L
    const val PARALLEL_THRESHOLD_BYTES = 2L * 1024L * 1024L // 2 MB
    const val PARALLEL_CONNECTIONS = 6
    const val STREAM_BUFFER_SIZE = 1024 * 1024 // 1 MB
    const val SOCKET_BUFFER_SIZE = 2 * 1024 * 1024 // 2 MB

    fun generateNodeId(): String = UUID.randomUUID().toString().replace("-", "").substring(0, 8)

    fun isImageFile(name: String): Boolean {
        val lower = name.lowercase()
        return lower.endsWith(".jpg") || lower.endsWith(".jpeg") ||
            lower.endsWith(".png") || lower.endsWith(".gif") ||
            lower.endsWith(".webp") || lower.endsWith(".bmp") ||
            lower.endsWith(".heic") || lower.endsWith(".heif")
    }

    fun formatSize(bytes: Long): String {
        if (bytes < 0) return "0 B"
        val units = arrayOf("B", "KB", "MB", "GB", "TB")
        var size = bytes.toDouble()
        var unit = 0
        while (size >= 1024.0 && unit < units.size - 1) {
            size /= 1024.0
            unit++
        }
        return if (unit == 0) "$bytes B" else String.format("%.2f %s", size, units[unit])
    }

    fun formatSpeed(bytesPerSec: Double): String {
        return when {
            bytesPerSec <= 0 -> "0 MB/s"
            bytesPerSec >= 1024.0 * 1024.0 * 1024.0 -> String.format("%.2f GB/s", bytesPerSec / (1024.0 * 1024.0 * 1024.0))
            bytesPerSec >= 1024.0 * 1024.0 -> String.format("%.1f MB/s", bytesPerSec / (1024.0 * 1024.0))
            bytesPerSec >= 1024.0 -> String.format("%.1f KB/s", bytesPerSec / 1024.0)
            else -> String.format("%.0f B/s", bytesPerSec)
        }
    }

    fun getBroadcastAddresses(): List<InetAddress> {
        val result = ArrayList<InetAddress>()
        val seen = HashSet<String>()
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            while (interfaces != null && interfaces.hasMoreElements()) {
                val nif = interfaces.nextElement()
                if (!nif.isUp || nif.isLoopback) continue
                for (ia in nif.interfaceAddresses) {
                    val addr = ia.address
                    val bcast = ia.broadcast
                    if (addr is Inet4Address && bcast != null) {
                        val key = bcast.hostAddress ?: continue
                        if (seen.add(key)) {
                            result.add(bcast)
                        }
                        if (addr.hostAddress?.startsWith("10.0.2.") == true && seen.add("10.0.2.2")) {
                            try {
                                result.add(InetAddress.getByName("10.0.2.2"))
                            } catch (_: Throwable) {
                            }
                        }
                    }
                }
            }
        } catch (_: Throwable) {
        }
        if (seen.add("255.255.255.255")) {
            try {
                result.add(InetAddress.getByName("255.255.255.255"))
            } catch (_: Throwable) {
            }
        }
        return result
    }
}

data class SharedFileEntry(
    val fid: String,
    val name: String,
    val size: Long,
    val uri: Uri
)

data class RemoteFileItem(
    val nodeId: String,
    val ip: String,
    val port: Int,
    val fid: String,
    val name: String,
    val size: Long
) {
    val uniqueKey: String
        get() = "$nodeId:$fid"
}

data class ChatMessage(
    val id: String,
    val senderId: String,
    val senderName: String,
    val text: String,
    val ts: Long
)

class ChatStore {
    private val lock = Any()
    private val byId = HashMap<String, ChatMessage>()
    private val sorted = ArrayList<ChatMessage>()
    private var seq = 0L

    @Volatile
    var chatHash: String = ""
        private set

    private var onChanged: ((List<ChatMessage>) -> Unit)? = null

    fun setOnChangedListener(cb: ((List<ChatMessage>) -> Unit)?) {
        onChanged = cb
        cb?.invoke(getSnapshot())
    }

    val count: Int
        get() = synchronized(lock) { sorted.size }

    fun getSnapshot(): List<ChatMessage> {
        synchronized(lock) {
            return ArrayList(sorted)
        }
    }

    fun createLocalMessage(nodeId: String, senderName: String, text: String): ChatMessage {
        val ts = System.currentTimeMillis()
        val s = synchronized(lock) { ++seq }
        val safeName = senderName.trim().ifEmpty {
            "匿名-" + if (nodeId.length >= 4) nodeId.substring(0, 4) else nodeId
        }
        return ChatMessage(
            id = "$nodeId-$ts-$s",
            senderId = nodeId,
            senderName = safeName,
            text = text,
            ts = ts
        )
    }

    fun mergeMessages(incoming: List<ChatMessage>): Boolean {
        if (incoming.isEmpty()) return false
        var added = false
        var snapshot: List<ChatMessage>? = null
        synchronized(lock) {
            for (msg in incoming) {
                if (msg.id.isEmpty()) continue
                if (byId.containsKey(msg.id)) continue
                byId[msg.id] = msg
                sorted.add(msg)
                added = true
            }
            if (added) {
                sorted.sortWith(Comparator { a, b ->
                    val cmp = a.ts.compareTo(b.ts)
                    if (cmp != 0) cmp else a.id.compareTo(b.id)
                })
                chatHash = computeHashLocked(sorted)
                snapshot = ArrayList(sorted)
            }
        }
        if (added && snapshot != null) {
            onChanged?.invoke(snapshot!!)
        }
        return added
    }

    private fun computeHashLocked(list: List<ChatMessage>): String {
        if (list.isEmpty()) return ""
        var hash: ULong = 14695981039346656037UL
        val prime: ULong = 1099511628211UL
        for (i in list.indices) {
            if (i > 0) {
                hash = hash xor 10UL
                hash *= prime
            }
            val bytes = list[i].id.toByteArray(Charsets.UTF_8)
            for (b in bytes) {
                hash = hash xor (b.toUByte().toULong())
                hash *= prime
            }
        }
        return hash.toString(16).padStart(16, '0')
    }
}
