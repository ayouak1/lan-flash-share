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
)
