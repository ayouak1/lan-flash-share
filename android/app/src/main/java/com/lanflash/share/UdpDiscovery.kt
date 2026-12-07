package com.lanflash.share

import android.content.Context
import android.net.wifi.WifiManager
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress

class UdpDiscovery(
    private val context: Context,
    private val server: HttpFileServer,
    private val onRemoteFilesUpdated: (List<RemoteFileItem>) -> Unit
) {
    private data class PeerState(
        val nodeId: String,
        var ip: String,
        var port: Int,
        var count: Int,
        var totalSize: Long,
        var lastSeenMs: Long,
        var generation: Long = 1L,
        var manifestLoaded: Boolean = false,
        var files: List<RemoteFileItem> = emptyList()
    )

    val nodeId: String = Protocol.generateNodeId()
    private val lock = Any()
    private val peers = HashMap<String, PeerState>()

    private var socket: DatagramSocket? = null
    private var scope: CoroutineScope? = null
    private var multicastLock: WifiManager.MulticastLock? = null

    fun start() {
        if (socket != null) return

        try {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            multicastLock = wm?.createMulticastLock("LanFlashShare")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Throwable) {
        }

        val ds = DatagramSocket(null).apply {
            reuseAddress = true
            broadcast = true
            bind(InetSocketAddress(Protocol.DISCOVERY_PORT))
        }
        socket = ds

        val s = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        scope = s

        s.launch { receiveLoop(ds) }
        s.launch { beaconAndExpiryLoop() }

        sendDiscoverProbe()
    }

    fun stop() {
        sendBye()
        try {
            socket?.close()
        } catch (_: Throwable) {
        }
        socket = null
        scope?.cancel()
        scope = null
        try {
            if (multicastLock?.isHeld == true) {
                multicastLock?.release()
            }
        } catch (_: Throwable) {
        }
        multicastLock = null
    }

    fun sendDiscoverProbe() {
        val obj = JSONObject().apply {
            put("v", 1)
            put("id", nodeId)
            put("discover", true)
        }
        scope?.launch { broadcastJson(obj.toString()) }
    }

    fun broadcastNow() {
        val (count, totalSize) = server.getStats()
        if (count <= 0) return
        val obj = JSONObject().apply {
            put("v", 1)
            put("id", nodeId)
            put("port", server.port)
            put("count", count)
            put("totalSize", totalSize)
        }
        scope?.launch { broadcastJson(obj.toString()) }
    }

    fun sendBye() {
        val ds = socket ?: return
        val obj = JSONObject().apply {
            put("v", 1)
            put("id", nodeId)
            put("bye", true)
        }
        val data = obj.toString().toByteArray(Charsets.UTF_8)
        Thread {
            for (addr in Protocol.getBroadcastAddresses()) {
                try {
                    ds.send(DatagramPacket(data, data.size, addr, Protocol.DISCOVERY_PORT))
                } catch (_: Throwable) {
                }
            }
        }.start()
    }

    private fun broadcastJson(json: String) {
        val ds = socket ?: return
        val data = json.toByteArray(Charsets.UTF_8)
        for (addr in Protocol.getBroadcastAddresses()) {
            try {
                ds.send(DatagramPacket(data, data.size, addr, Protocol.DISCOVERY_PORT))
            } catch (_: Throwable) {
            }
        }
    }

    private fun sendJsonTo(json: String, addr: InetAddress, port: Int) {
        val ds = socket ?: return
        try {
            val data = json.toByteArray(Charsets.UTF_8)
            ds.send(DatagramPacket(data, data.size, addr, port))
        } catch (_: Throwable) {
        }
    }

    private suspend fun receiveLoop(ds: DatagramSocket) {
        val buf = ByteArray(4096)
        while (scope?.isActive == true && !ds.isClosed) {
            try {
                val pkt = DatagramPacket(buf, buf.size)
                ds.receive(pkt)
                val jsonStr = String(pkt.data, pkt.offset, pkt.length, Charsets.UTF_8)
                val obj = JSONObject(jsonStr)
                val id = obj.optString("id", "")
                if (id.isEmpty() || id == nodeId) continue

                if (obj.optBoolean("discover", false)) {
                    val (count, totalSize) = server.getStats()
                    if (count > 0) {
                        val reply = JSONObject().apply {
                            put("v", 1)
                            put("id", nodeId)
                            put("port", server.port)
                            put("count", count)
                            put("totalSize", totalSize)
                        }
                        sendJsonTo(reply.toString(), pkt.address, pkt.port)
                    }
                    continue
                }

                val bye = obj.optBoolean("bye", false)
                val count = obj.optInt("count", 0)
                if (bye || count <= 0) {
                    val removed = synchronized(lock) { peers.remove(id) != null }
                    if (removed) notifyChanged()
                    continue
                }

                val senderIp = pkt.address.hostAddress ?: continue
                val port = obj.optInt("port", Protocol.DEFAULT_HTTP_PORT)
                val totalSize = obj.optLong("totalSize", 0L)
                val now = System.currentTimeMillis()
                var needFetch = false
                var fetchGen = 0L

                synchronized(lock) {
                    val existing = peers[id]
                    if (existing == null) {
                        val st = PeerState(id, senderIp, port, count, totalSize, now, generation = 1L, manifestLoaded = false)
                        peers[id] = st
                        needFetch = true
                        fetchGen = st.generation
                    } else {
                        existing.lastSeenMs = now
                        if (!existing.manifestLoaded || existing.ip != senderIp || existing.port != port ||
                            existing.count != count || existing.totalSize != totalSize
                        ) {
                            existing.ip = senderIp
                            existing.port = port
                            existing.count = count
                            existing.totalSize = totalSize
                            existing.generation++
                            existing.manifestLoaded = false
                            needFetch = true
                            fetchGen = existing.generation
                        }
                    }
                }

                if (needFetch) {
                    val gen = fetchGen
                    scope?.launch { fetchManifest(id, senderIp, port, gen) }
                }
            } catch (_: Throwable) {
                if (ds.isClosed) break
                delay(100)
            }
        }
    }

    private suspend fun beaconAndExpiryLoop() {
        while (scope?.isActive == true) {
            broadcastNow()
            val cutoff = System.currentTimeMillis() - Protocol.PEER_TIMEOUT_MS
            var changed = false
            synchronized(lock) {
                val it = peers.entries.iterator()
                while (it.hasNext()) {
                    if (it.next().value.lastSeenMs < cutoff) {
                        it.remove()
                        changed = true
                    }
                }
            }
            if (changed) notifyChanged()
            delay(Protocol.BEACON_INTERVAL_MS)
        }
    }

    private fun fetchManifest(peerId: String, ip: String, port: Int, expectedGen: Long) {
        try {
            val jsonStr = MultiDownloader.httpGetString(ip, port, "/manifest") ?: return
            val root = JSONObject(jsonStr)
            val arr = root.optJSONArray("files") ?: return
            val list = ArrayList<RemoteFileItem>(arr.length())
            for (i in 0 until arr.length()) {
                val f = arr.getJSONObject(i)
                list.add(
                    RemoteFileItem(
                        nodeId = peerId,
                        ip = ip,
                        port = port,
                        fid = f.getString("fid"),
                        name = f.getString("name"),
                        size = f.getLong("size")
                    )
                )
            }
            var updated = false
            synchronized(lock) {
                val st = peers[peerId]
                if (st != null && st.generation == expectedGen) {
                    st.files = list
                    st.manifestLoaded = true
                    updated = true
                }
            }
            if (updated) notifyChanged()
        } catch (_: Throwable) {
        }
    }

    private fun notifyChanged() {
        val all = ArrayList<RemoteFileItem>()
        synchronized(lock) {
            for (p in peers.values) {
                all.addAll(p.files)
            }
        }
        onRemoteFilesUpdated(all)
    }
}
