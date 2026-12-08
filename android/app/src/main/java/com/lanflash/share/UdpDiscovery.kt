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
import org.json.JSONArray
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress

class UdpDiscovery(
    private val context: Context,
    private val server: HttpFileServer,
    private val onRemoteFilesUpdated: (List<RemoteFileItem>) -> Unit,
    private val onPeerCountUpdated: ((Int) -> Unit)? = null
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
        var chatHash: String = "",
        var lastFetchedChatHash: String = "",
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

    private fun buildBeaconJson(): String {
        val (count, totalSize) = server.getStats()
        return JSONObject().apply {
            put("v", 1)
            put("id", nodeId)
            put("port", server.port)
            put("count", count)
            put("totalSize", totalSize)
            put("chatCount", server.chat.count)
            put("chatHash", server.chat.chatHash)
        }.toString()
    }

    fun broadcastNow() {
        if (socket == null) return
        scope?.launch { broadcastJson(buildBeaconJson()) }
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

    fun sendChatMessage(senderName: String, text: String) {
        val trimmed = text.trim()
        if (trimmed.isEmpty()) return
        val msg = server.chat.createLocalMessage(nodeId, senderName, trimmed)
        server.chat.mergeMessages(listOf(msg))
        broadcastNow()

        val targets = synchronized(lock) {
            peers.values.filter { it.port > 0 }.map { Pair(it.ip, it.port) }
        }
        if (targets.isEmpty()) return

        val msgObj = JSONObject().apply {
            put("id", msg.id)
            put("senderId", msg.senderId)
            put("senderName", msg.senderName)
            put("text", msg.text)
            put("ts", msg.ts)
        }
        val arr = JSONArray().apply { put(msgObj) }
        val json = JSONObject().apply { put("messages", arr) }.toString()

        for ((ip, port) in targets) {
            scope?.launch {
                try {
                    MultiDownloader.httpPostJson(ip, port, "/chat", json, 2500)
                } catch (_: Throwable) {
                }
            }
        }
    }

    fun getOnlinePeerCount(): Int = synchronized(lock) { peers.size }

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
                    sendJsonTo(buildBeaconJson(), pkt.address, pkt.port)
                    continue
                }

                val bye = obj.optBoolean("bye", false)
                if (bye) {
                    var removed = false
                    var peerCount = 0
                    synchronized(lock) {
                        removed = peers.remove(id) != null
                        peerCount = peers.size
                    }
                    if (removed) {
                        notifyChanged()
                        onPeerCountUpdated?.invoke(peerCount)
                    }
                    continue
                }

                val port = obj.optInt("port", 0)
                if (port <= 0) continue

                val senderIp = pkt.address.hostAddress ?: continue
                val count = obj.optInt("count", 0)
                val totalSize = obj.optLong("totalSize", 0L)
                val peerChatHash = obj.optString("chatHash", "")
                val now = System.currentTimeMillis()
                var needFetchFiles = false
                var filesCleared = false
                var needFetchChat = false
                var peerCountChanged = false
                var currentPeerCount = 0
                var fetchGen = 0L

                synchronized(lock) {
                    val existing = peers[id]
                    if (existing == null) {
                        val st = PeerState(
                            nodeId = id,
                            ip = senderIp,
                            port = port,
                            count = count,
                            totalSize = totalSize,
                            lastSeenMs = now,
                            generation = 1L,
                            manifestLoaded = count <= 0,
                            chatHash = peerChatHash
                        )
                        peers[id] = st
                        peerCountChanged = true
                        currentPeerCount = peers.size
                        if (count > 0) {
                            needFetchFiles = true
                            fetchGen = st.generation
                        }
                        if (peerChatHash.isNotEmpty() &&
                            peerChatHash != server.chat.chatHash &&
                            peerChatHash != st.lastFetchedChatHash
                        ) {
                            st.lastFetchedChatHash = peerChatHash
                            needFetchChat = true
                        }
                    } else {
                        existing.lastSeenMs = now
                        existing.chatHash = peerChatHash
                        if (count <= 0) {
                            if (existing.files.isNotEmpty()) {
                                existing.files = emptyList()
                                filesCleared = true
                            }
                            existing.ip = senderIp
                            existing.port = port
                            existing.count = 0
                            existing.totalSize = 0L
                            existing.manifestLoaded = true
                        } else if (!existing.manifestLoaded || existing.ip != senderIp || existing.port != port ||
                            existing.count != count || existing.totalSize != totalSize
                        ) {
                            existing.ip = senderIp
                            existing.port = port
                            existing.count = count
                            existing.totalSize = totalSize
                            existing.generation++
                            existing.manifestLoaded = false
                            needFetchFiles = true
                            fetchGen = existing.generation
                        }
                        if (peerChatHash.isNotEmpty() &&
                            peerChatHash != server.chat.chatHash &&
                            peerChatHash != existing.lastFetchedChatHash
                        ) {
                            existing.lastFetchedChatHash = peerChatHash
                            needFetchChat = true
                        }
                    }
                }

                if (peerCountChanged) onPeerCountUpdated?.invoke(currentPeerCount)
                if (filesCleared) notifyChanged()
                if (needFetchFiles) {
                    val gen = fetchGen
                    scope?.launch { fetchManifest(id, senderIp, port, gen) }
                }
                if (needFetchChat) {
                    scope?.launch { fetchChat(id, senderIp, port, peerChatHash) }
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
            var peerCount = 0
            synchronized(lock) {
                val it = peers.entries.iterator()
                while (it.hasNext()) {
                    if (it.next().value.lastSeenMs < cutoff) {
                        it.remove()
                        changed = true
                    }
                }
                peerCount = peers.size
            }
            if (changed) {
                notifyChanged()
                onPeerCountUpdated?.invoke(peerCount)
            }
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

    private fun fetchChat(peerId: String, ip: String, port: Int, expectedHash: String) {
        try {
            val jsonStr = MultiDownloader.httpGetString(ip, port, "/chat") ?: return
            val root = JSONObject(jsonStr)
            val arr = root.optJSONArray("messages") ?: return
            val list = ArrayList<ChatMessage>(arr.length())
            for (i in 0 until arr.length()) {
                val m = arr.optJSONObject(i) ?: continue
                val id = m.optString("id", "")
                if (id.isNotEmpty()) {
                    list.add(
                        ChatMessage(
                            id = id,
                            senderId = m.optString("senderId", ""),
                            senderName = m.optString("senderName", "匿名"),
                            text = m.optString("text", ""),
                            ts = m.optLong("ts", 0L)
                        )
                    )
                }
            }
            if (list.isNotEmpty()) {
                server.chat.mergeMessages(list)
            }
        } catch (_: Throwable) {
            synchronized(lock) {
                val st = peers[peerId]
                if (st != null && st.lastFetchedChatHash == expectedHash) {
                    st.lastFetchedChatHash = ""
                }
            }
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
