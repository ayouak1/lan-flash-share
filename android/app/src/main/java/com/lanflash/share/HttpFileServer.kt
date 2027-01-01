package com.lanflash.share

import android.content.ContentResolver
import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.ServerSocket
import java.net.Socket
import java.net.URLEncoder
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.util.concurrent.atomic.AtomicInteger

class HttpFileServer(private val context: Context) {
    private val lock = Any()
    private val files = LinkedHashMap<String, SharedFileEntry>()
    private val nextFid = AtomicInteger(1)
    val chat = ChatStore()

    private var serverSocket: ServerSocket? = null
    private var scope: CoroutineScope? = null

    @Volatile
    var port: Int = 0
        private set

    fun start(preferredPort: Int = Protocol.DEFAULT_HTTP_PORT) {
        if (serverSocket != null) return
        val ss = try {
            ServerSocket(preferredPort, 128)
        } catch (_: Throwable) {
            ServerSocket(0, 128)
        }
        serverSocket = ss
        port = ss.localPort
        val s = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        scope = s
        s.launch {
            while (isActive && !ss.isClosed) {
                try {
                    val client = ss.accept()
                    launch { handleClient(client) }
                } catch (_: Throwable) {
                    if (ss.isClosed) break
                }
            }
        }
    }

    fun stop() {
        try {
            serverSocket?.close()
        } catch (_: Throwable) {
        }
        serverSocket = null
        scope?.cancel()
        scope = null
    }

    fun addUris(uris: List<Uri>) {
        val resolver = context.contentResolver
        synchronized(lock) {
            val existing = files.values.map { it.uri.toString() }.toHashSet()
            for (uri in uris) {
                if (existing.contains(uri.toString())) continue
                val meta = queryUriMeta(resolver, uri) ?: continue
                val fid = nextFid.getAndIncrement().toString()
                files[fid] = SharedFileEntry(fid, meta.first, meta.second, uri)
                existing.add(uri.toString())
            }
        }
    }

    fun removeByFid(fid: String) {
        synchronized(lock) {
            files.remove(fid)
        }
    }

    fun clear() {
        synchronized(lock) {
            files.clear()
        }
    }

    fun getSnapshot(): List<SharedFileEntry> {
        synchronized(lock) {
            return files.values.toList()
        }
    }

    fun getStats(): Pair<Int, Long> {
        synchronized(lock) {
            var total = 0L
            for (f in files.values) total += f.size
            return Pair(files.size, total)
        }
    }

    private fun queryUriMeta(resolver: ContentResolver, uri: Uri): Pair<String, Long>? {
        if ("file".equals(uri.scheme, ignoreCase = true) && !uri.path.isNullOrBlank()) {
            val f = File(uri.path!!)
            if (f.exists()) {
                return Pair(f.name, f.length())
            }
        }
        var name = "shared_file"
        var size = -1L
        try {
            resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val nameIdx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    val sizeIdx = cursor.getColumnIndex(OpenableColumns.SIZE)
                    if (nameIdx >= 0 && !cursor.isNull(nameIdx)) {
                        val n = cursor.getString(nameIdx)
                        if (!n.isNullOrBlank()) name = n
                    }
                    if (sizeIdx >= 0 && !cursor.isNull(sizeIdx)) {
                        size = cursor.getLong(sizeIdx)
                    }
                }
            }
        } catch (_: Throwable) {
        }
        if (name == "shared_file") {
            val seg = uri.lastPathSegment?.substringAfterLast('/')
            if (!seg.isNullOrBlank()) name = seg
        }
        if (!name.contains('.')) {
            val mime = try {
                resolver.getType(uri)
            } catch (_: Throwable) {
                null
            }
            val ext = resolveExtensionFromMime(mime)
            if (!ext.isNullOrBlank()) {
                name = "$name.$ext"
            }
        }
        if (size < 0) {
            try {
                resolver.openAssetFileDescriptor(uri, "r")?.use { afd ->
                    if (afd.length >= 0) size = afd.length
                }
            } catch (_: Throwable) {
            }
        }
        if (size < 0) size = 0L
        return Pair(name, size)
    }

    private fun resolveExtensionFromMime(mime: String?): String? {
        if (mime.isNullOrBlank()) return null
        return when (mime.lowercase()) {
            "image/jpeg", "image/jpg" -> "jpg"
            "image/png" -> "png"
            "image/webp" -> "webp"
            "image/gif" -> "gif"
            "image/bmp", "image/x-ms-bmp" -> "bmp"
            "image/heic" -> "heic"
            "image/heif" -> "heif"
            "video/mp4" -> "mp4"
            "video/quicktime" -> "mov"
            "video/x-matroska" -> "mkv"
            "video/webm" -> "webm"
            else -> MimeTypeMap.getSingleton().getExtensionFromMimeType(mime.lowercase())
        }
    }

    private fun handleClient(client: Socket) {
        try {
            client.tcpNoDelay = true
            client.sendBufferSize = Protocol.SOCKET_BUFFER_SIZE
            client.soTimeout = 30000

            client.use { sock ->
                val input = sock.getInputStream()
                val output = sock.getOutputStream()
                val initialBuf = ByteArray(8192)
                var initialTotal = 0
                var headerEnd = -1
                while (initialTotal < initialBuf.size) {
                    val n = input.read(initialBuf, initialTotal, initialBuf.size - initialTotal)
                    if (n <= 0) break
                    initialTotal += n
                    val scanStart = maxOf(0, initialTotal - n - 3)
                    for (i in scanStart..(initialTotal - 4)) {
                        if (initialBuf[i] == '\r'.code.toByte() &&
                            initialBuf[i + 1] == '\n'.code.toByte() &&
                            initialBuf[i + 2] == '\r'.code.toByte() &&
                            initialBuf[i + 3] == '\n'.code.toByte()
                        ) {
                            headerEnd = i
                            break
                        }
                    }
                    if (headerEnd >= 0) break
                }
                if (headerEnd < 0) return

                val header = String(initialBuf, 0, headerEnd, Charsets.US_ASCII)
                val lines = header.split("\r\n")
                if (lines.isEmpty()) return
                val parts = lines[0].split(" ")
                if (parts.size < 2) return

                val method = parts[0].uppercase()
                var path = parts[1]
                val qIdx = path.indexOf('?')
                if (qIdx >= 0) path = path.substring(0, qIdx)

                var rangeHeader: String? = null
                var contentLength = 0
                for (i in 1 until lines.size) {
                    if (lines[i].startsWith("Range:", ignoreCase = true)) {
                        rangeHeader = lines[i].substring(6).trim()
                    } else if (lines[i].startsWith("Content-Length:", ignoreCase = true)) {
                        contentLength = lines[i].substring(15).trim().toIntOrNull() ?: 0
                    }
                }

                if (path == "/manifest" && (method == "GET" || method == "HEAD")) {
                    sendManifest(output, method == "HEAD")
                    return
                }

                if (path == "/chat" && (method == "GET" || method == "HEAD")) {
                    sendChat(output, method == "HEAD")
                    return
                }

                if (path == "/chat" && method == "POST") {
                    val bodyBytes = readBody(input, initialBuf, headerEnd + 4, initialTotal, contentLength)
                    val bodyText = String(bodyBytes, Charsets.UTF_8)
                    try {
                        val root = JSONObject(bodyText)
                        val arr = root.optJSONArray("messages")
                        if (arr != null) {
                            val list = ArrayList<ChatMessage>(arr.length())
                            for (i in 0 until arr.length()) {
                                val m = arr.optJSONObject(i) ?: continue
                                val id = m.optString("id", "")
                                val text = m.optString("text", "")
                                if (id.isNotEmpty()) {
                                    list.add(
                                        ChatMessage(
                                            id = id,
                                            senderId = m.optString("senderId", ""),
                                            senderName = m.optString("senderName", "匿名"),
                                            text = text,
                                            ts = m.optLong("ts", 0L)
                                        )
                                    )
                                }
                            }
                            chat.mergeMessages(list)
                        }
                    } catch (_: Throwable) {
                    }
                    sendSimple(output, "200 OK", "application/json", "{\"ok\":true}")
                    return
                }

                if (path.startsWith("/file/") && (method == "GET" || method == "HEAD")) {
                    val fid = path.substring("/file/".length).trim('/')
                    sendFile(output, fid, rangeHeader, method == "HEAD")
                    return
                }

                sendSimple(output, "404 Not Found", "text/plain", "Not Found")
            }
        } catch (_: Throwable) {
        }
    }

    private fun readBody(
        input: InputStream,
        initialBuf: ByteArray,
        bodyStart: Int,
        initialTotal: Int,
        contentLength: Int
    ): ByteArray {
        if (contentLength <= 0 || contentLength > 16 * 1024 * 1024) return ByteArray(0)
        val body = ByteArray(contentLength)
        val already = minOf(contentLength, maxOf(0, initialTotal - bodyStart))
        if (already > 0) {
            System.arraycopy(initialBuf, bodyStart, body, 0, already)
        }
        var offset = already
        while (offset < contentLength) {
            val n = input.read(body, offset, contentLength - offset)
            if (n <= 0) break
            offset += n
        }
        return if (offset < contentLength) body.copyOf(offset) else body
    }

    private fun sendChat(output: OutputStream, headOnly: Boolean) {
        val arr = JSONArray()
        for (m in chat.getSnapshot()) {
            val obj = JSONObject()
            obj.put("id", m.id)
            obj.put("senderId", m.senderId)
            obj.put("senderName", m.senderName)
            obj.put("text", m.text)
            obj.put("ts", m.ts)
            arr.put(obj)
        }
        val root = JSONObject()
        root.put("messages", arr)
        val body = root.toString().toByteArray(Charsets.UTF_8)

        val headers = buildString {
            append("HTTP/1.1 200 OK\r\n")
            append("Content-Type: application/json; charset=utf-8\r\n")
            append("Content-Length: ").append(body.size).append("\r\n")
            append("Connection: close\r\n\r\n")
        }.toByteArray(Charsets.US_ASCII)

        output.write(headers)
        if (!headOnly && body.isNotEmpty()) {
            output.write(body)
        }
        output.flush()
    }

    private fun sendManifest(output: OutputStream, headOnly: Boolean) {
        val arr = JSONArray()
        val snapshot = getSnapshot()
        for (f in snapshot) {
            val obj = JSONObject()
            obj.put("fid", f.fid)
            obj.put("name", f.name)
            obj.put("size", f.size)
            arr.put(obj)
        }
        val root = JSONObject()
        root.put("files", arr)
        val body = root.toString().toByteArray(Charsets.UTF_8)

        val headers = buildString {
            append("HTTP/1.1 200 OK\r\n")
            append("Content-Type: application/json; charset=utf-8\r\n")
            append("Content-Length: ").append(body.size).append("\r\n")
            append("Connection: close\r\n\r\n")
        }.toByteArray(Charsets.US_ASCII)

        output.write(headers)
        if (!headOnly && body.isNotEmpty()) {
            output.write(body)
        }
        output.flush()
    }

    private fun sendFile(output: OutputStream, fid: String, rangeHeader: String?, headOnly: Boolean) {
        val entry = synchronized(lock) { files[fid] }
        if (entry == null) {
            sendSimple(output, "404 Not Found", "text/plain", "File Not Found")
            return
        }

        val fileSize = entry.size
        var start = 0L
        var end = if (fileSize > 0) fileSize - 1 else 0L
        var isPartial = false

        if (!rangeHeader.isNullOrEmpty() && rangeHeader.startsWith("bytes=", ignoreCase = true)) {
            val spec = rangeHeader.substring(6).trim()
            val dash = spec.indexOf('-')
            if (dash >= 0) {
                val s1 = spec.substring(0, dash).trim()
                val s2 = spec.substring(dash + 1).trim()
                var parsedStart = 0L
                var parsedEnd = fileSize - 1
                var ok = true
                if (s1.isNotEmpty()) {
                    val p1 = s1.toLongOrNull()
                    if (p1 == null) ok = false else parsedStart = p1
                    if (ok && s2.isNotEmpty()) {
                        val p2 = s2.toLongOrNull()
                        if (p2 == null) ok = false else parsedEnd = p2
                    }
                } else if (s2.isNotEmpty()) {
                    val suffix = s2.toLongOrNull()
                    if (suffix == null) ok = false else {
                        parsedStart = maxOf(0L, fileSize - suffix)
                        parsedEnd = fileSize - 1
                    }
                } else {
                    ok = false
                }

                if (!ok || fileSize == 0L || parsedStart < 0 || parsedStart >= fileSize || parsedEnd < parsedStart) {
                    val err = "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */$fileSize\r\nConnection: close\r\n\r\n"
                    output.write(err.toByteArray(Charsets.US_ASCII))
                    output.flush()
                    return
                }
                start = parsedStart
                end = minOf(parsedEnd, fileSize - 1)
                isPartial = true
            }
        }

        val contentLength = if (fileSize == 0L) 0L else (end - start + 1)
        val encodedName = URLEncoder.encode(entry.name, "UTF-8").replace("+", "%20")

        val headers = buildString {
            append(if (isPartial) "HTTP/1.1 206 Partial Content\r\n" else "HTTP/1.1 200 OK\r\n")
            append("Content-Type: application/octet-stream\r\n")
            append("Accept-Ranges: bytes\r\n")
            append("Content-Length: ").append(contentLength).append("\r\n")
            if (isPartial) {
                append("Content-Range: bytes ").append(start).append("-").append(end).append("/").append(fileSize).append("\r\n")
            }
            append("Content-Disposition: attachment; filename*=UTF-8''").append(encodedName).append("\r\n")
            append("Connection: close\r\n\r\n")
        }.toByteArray(Charsets.US_ASCII)

        output.write(headers)
        if (headOnly || contentLength == 0L) {
            output.flush()
            return
        }

        val resolver = context.contentResolver
        var streamed = false
        try {
            resolver.openFileDescriptor(entry.uri, "r")?.use { pfd ->
                FileInputStream(pfd.fileDescriptor).use { fis ->
                    val ch: FileChannel = fis.channel
                    ch.position(start)
                    val buffer = ByteArray(Protocol.STREAM_BUFFER_SIZE)
                    val bb = ByteBuffer.wrap(buffer)
                    var remaining = contentLength
                    while (remaining > 0) {
                        bb.clear()
                        if (remaining < buffer.size) {
                            bb.limit(remaining.toInt())
                        }
                        val read = ch.read(bb)
                        if (read <= 0) break
                        output.write(buffer, 0, read)
                        remaining -= read
                    }
                    streamed = true
                }
            }
        } catch (_: Throwable) {
        }

        if (!streamed) {
            resolver.openInputStream(entry.uri)?.use { stream ->
                val discardBuf = ByteArray(8192)
                var toSkip = start
                while (toSkip > 0) {
                    val skipped = stream.skip(toSkip)
                    if (skipped > 0) {
                        toSkip -= skipped
                    } else {
                        val n = stream.read(discardBuf, 0, minOf(discardBuf.size.toLong(), toSkip).toInt())
                        if (n < 0) break
                        toSkip -= n
                    }
                }
                if (toSkip > 0) return
                val buffer = ByteArray(Protocol.STREAM_BUFFER_SIZE)
                var remaining = contentLength
                while (remaining > 0) {
                    val toRead = minOf(buffer.size.toLong(), remaining).toInt()
                    val read = stream.read(buffer, 0, toRead)
                    if (read <= 0) break
                    output.write(buffer, 0, read)
                    remaining -= read
                }
            }
        }
        output.flush()
    }

    private fun sendSimple(output: OutputStream, status: String, contentType: String, bodyText: String) {
        val body = bodyText.toByteArray(Charsets.UTF_8)
        val headers = "HTTP/1.1 $status\r\nContent-Type: $contentType; charset=utf-8\r\nContent-Length: ${body.size}\r\nConnection: close\r\n\r\n"
        output.write(headers.toByteArray(Charsets.US_ASCII))
        output.write(body)
        output.flush()
    }
}
