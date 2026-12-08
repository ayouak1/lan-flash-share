package com.lanflash.share

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.DocumentsContract
import android.provider.MediaStore
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.RandomAccessFile
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong

object MultiDownloader {

    fun httpGetString(ip: String, port: Int, path: String, timeoutMs: Int = 4000): String? {
        Socket().use { sock ->
            sock.tcpNoDelay = true
            sock.soTimeout = timeoutMs
            sock.connect(InetSocketAddress(ip, port), timeoutMs)
            val req = "GET $path HTTP/1.1\r\nHost: $ip:$port\r\nConnection: close\r\n\r\n"
            sock.getOutputStream().write(req.toByteArray(Charsets.US_ASCII))

            val input = sock.getInputStream()
            val ms = ByteArrayOutputStream()
            val buf = ByteArray(8192)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                ms.write(buf, 0, n)
            }
            val raw = ms.toByteArray()
            val headerEnd = findHeaderEnd(raw, raw.size)
            if (headerEnd < 0) return null
            val headerText = String(raw, 0, headerEnd, Charsets.US_ASCII)
            if (!headerText.startsWith("HTTP/1.1 200") && !headerText.startsWith("HTTP/1.0 200")) {
                return null
            }
            val bodyStart = headerEnd + 4
            return String(raw, bodyStart, raw.size - bodyStart, Charsets.UTF_8)
        }
    }

    fun httpPostJson(ip: String, port: Int, path: String, jsonBody: String, timeoutMs: Int = 4000): String? {
        Socket().use { sock ->
            sock.tcpNoDelay = true
            sock.soTimeout = timeoutMs
            sock.connect(InetSocketAddress(ip, port), timeoutMs)
            val bodyBytes = jsonBody.toByteArray(Charsets.UTF_8)
            val header = "POST $path HTTP/1.1\r\nHost: $ip:$port\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: ${bodyBytes.size}\r\nConnection: close\r\n\r\n"
            val out = sock.getOutputStream()
            out.write(header.toByteArray(Charsets.US_ASCII))
            if (bodyBytes.isNotEmpty()) {
                out.write(bodyBytes)
            }
            out.flush()

            val input = sock.getInputStream()
            val ms = ByteArrayOutputStream()
            val buf = ByteArray(4096)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                ms.write(buf, 0, n)
            }
            val raw = ms.toByteArray()
            val headerEnd = findHeaderEnd(raw, raw.size)
            if (headerEnd < 0) return null
            val bodyStart = headerEnd + 4
            return String(raw, bodyStart, raw.size - bodyStart, Charsets.UTF_8)
        }
    }

    suspend fun downloadFile(
        context: Context,
        item: RemoteFileItem,
        customTreeUri: Uri? = null,
        onProgress: (done: Long, total: Long, speedBytesPerSec: Double) -> Unit
    ): String = coroutineScope {
        val safeName = sanitizeFileName(item.name)

        if (customTreeUri != null) {
            val resolver = context.contentResolver
            val parentDocUri = DocumentsContract.buildDocumentUriUsingTree(
                customTreeUri,
                DocumentsContract.getTreeDocumentId(customTreeUri)
            )
            val docUri = DocumentsContract.createDocument(
                resolver,
                parentDocUri,
                "application/octet-stream",
                safeName
            ) ?: throw IOException("无法在自定义目录创建文件")
            try {
                val pfd = resolver.openFileDescriptor(docUri, "rw")
                    ?: throw IOException("无法打开自定义目录文件")
                pfd.use { fd ->
                    FileOutputStream(fd.fileDescriptor).channel.use { channel ->
                        if (item.size <= 0L) {
                            channel.truncate(0L)
                            onProgress(0L, 0L, 0.0)
                        } else {
                            channel.truncate(item.size)
                            downloadParallelToChannel(item, channel, onProgress)
                        }
                    }
                }
                return@coroutineScope safeName
            } catch (t: Throwable) {
                try {
                    DocumentsContract.deleteDocument(resolver, docUri)
                } catch (_: Throwable) {
                }
                throw t
            }
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val resolver = context.contentResolver
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LanShare")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IOException("MediaStore insert failed")

            var directChannelWorked = false
            try {
                val pfd = try {
                    resolver.openFileDescriptor(uri, "rw")
                } catch (_: Throwable) {
                    null
                }
                if (pfd != null) {
                    directChannelWorked = true
                    pfd.use { fd ->
                        FileOutputStream(fd.fileDescriptor).channel.use { channel ->
                            if (item.size <= 0L) {
                                channel.truncate(0L)
                                onProgress(0L, 0L, 0.0)
                            } else {
                                channel.truncate(item.size)
                                downloadParallelToChannel(item, channel, onProgress)
                            }
                        }
                    }
                    values.clear()
                    values.put(MediaStore.Downloads.IS_PENDING, 0)
                    resolver.update(uri, values, null, null)
                    return@coroutineScope "Downloads/LanShare/$safeName"
                }
            } catch (t: Throwable) {
                try {
                    resolver.delete(uri, null, null)
                } catch (_: Throwable) {
                }
                if (directChannelWorked || t is CancellationException) throw t
            }
            if (!directChannelWorked) {
                try {
                    resolver.delete(uri, null, null)
                } catch (_: Throwable) {
                }
            }
        }

        // Fallback for Android <= 9 or devices where MediaStore rw FileDescriptor is unsupported
        val tempFile = File(context.cacheDir, "part_${UUID.randomUUID().toString().take(8)}_$safeName")
        try {
            if (item.size <= 0L) {
                tempFile.writeBytes(ByteArray(0))
                onProgress(0L, 0L, 0.0)
                return@coroutineScope saveToDownloads(context, tempFile, safeName)
            }

            RandomAccessFile(tempFile, "rw").use { raf ->
                raf.setLength(item.size)
                downloadParallelToChannel(item, raf.channel, onProgress)
            }
            saveToDownloads(context, tempFile, safeName)
        } finally {
            if (tempFile.exists()) {
                tempFile.delete()
            }
        }
    }

    private suspend fun downloadParallelToChannel(
        item: RemoteFileItem,
        channel: FileChannel,
        onProgress: (done: Long, total: Long, speedBytesPerSec: Double) -> Unit
    ) = coroutineScope {
        val connCount = if (item.size >= Protocol.PARALLEL_THRESHOLD_BYTES) Protocol.PARALLEL_CONNECTIONS else 1
        val chunkSize = item.size / connCount
        val downloaded = AtomicLong(0L)
        val startNs = System.nanoTime()

        val progressJob = launch(Dispatchers.IO) {
            while (isActive) {
                val cur = downloaded.get()
                val secs = maxOf(0.05, (System.nanoTime() - startNs) / 1_000_000_000.0)
                onProgress(cur, item.size, cur / secs)
                delay(150)
            }
        }

        val jobs = (0 until connCount).map { idx ->
            val start = idx * chunkSize
            val end = if (idx == connCount - 1) item.size - 1 else (idx + 1) * chunkSize - 1
            async(Dispatchers.IO) {
                val parentJob = coroutineContext[Job]
                downloadRangeToChannel(item.ip, item.port, "/file/${item.fid}", channel, start, end, parentJob) { delta ->
                    downloaded.addAndGet(delta.toLong())
                }
            }
        }
        try {
            jobs.awaitAll()
        } finally {
            progressJob.cancel()
        }

        val elapsedSecs = maxOf(0.001, (System.nanoTime() - startNs) / 1_000_000_000.0)
        onProgress(item.size, item.size, item.size / elapsedSecs)
    }

    private fun downloadRangeToChannel(
        ip: String,
        port: Int,
        path: String,
        channel: FileChannel,
        start: Long,
        end: Long,
        job: Job?,
        onBytes: (Int) -> Unit
    ) {
        val expected = end - start + 1
        val sock = Socket()
        val reg = job?.invokeOnCompletion {
            try {
                sock.close()
            } catch (_: Throwable) {
            }
        }
        try {
            sock.use { s ->
                s.tcpNoDelay = true
                s.receiveBufferSize = Protocol.SOCKET_BUFFER_SIZE
                s.soTimeout = 30000
                s.connect(InetSocketAddress(ip, port), 5000)

                val req = "GET $path HTTP/1.1\r\nHost: $ip:$port\r\nRange: bytes=$start-$end\r\nConnection: close\r\n\r\n"
                s.getOutputStream().write(req.toByteArray(Charsets.US_ASCII))

                val input = s.getInputStream()
                val headerBuf = ByteArray(16384)
                var filled = 0
                var headerEnd = -1
                while (filled < headerBuf.size) {
                    val n = input.read(headerBuf, filled, headerBuf.size - filled)
                    if (n <= 0) break
                    filled += n
                    headerEnd = findHeaderEnd(headerBuf, filled)
                    if (headerEnd >= 0) break
                }
                if (headerEnd < 0) throw IOException("Invalid HTTP response header")

                val headerText = String(headerBuf, 0, headerEnd, Charsets.US_ASCII)
                val is206 = headerText.startsWith("HTTP/1.1 206") || headerText.startsWith("HTTP/1.0 206")
                val is200 = headerText.startsWith("HTTP/1.1 200") || headerText.startsWith("HTTP/1.0 200")
                if (!is206 && !(start == 0L && is200)) {
                    throw IOException("HTTP error: ${headerText.lineSequence().firstOrNull()}")
                }

                var pos = start
                var written = 0L
                val bodyOffset = headerEnd + 4
                val initialLen = filled - bodyOffset
                if (initialLen > 0) {
                    val toWrite = minOf(initialLen.toLong(), expected).toInt()
                    val bb = ByteBuffer.wrap(headerBuf, bodyOffset, toWrite)
                    while (bb.hasRemaining()) {
                        pos += channel.write(bb, pos)
                    }
                    written += toWrite
                    onBytes(toWrite)
                }

                val buf = ByteArray(Protocol.STREAM_BUFFER_SIZE)
                while (written < expected) {
                    val toRead = minOf(buf.size.toLong(), expected - written).toInt()
                    val n = input.read(buf, 0, toRead)
                    if (n <= 0) break
                    val bb = ByteBuffer.wrap(buf, 0, n)
                    while (bb.hasRemaining()) {
                        pos += channel.write(bb, pos)
                    }
                    written += n
                    onBytes(n)
                }
                if (written != expected) {
                    throw IOException("Incomplete range: $written/$expected")
                }
            }
        } finally {
            reg?.dispose()
        }
    }

    private fun saveToDownloads(context: Context, tempFile: File, fileName: String): String {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LanShare")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IOException("MediaStore insert failed")

            resolver.openOutputStream(uri)?.use { out ->
                FileInputStream(tempFile).use { inp ->
                    val buf = ByteArray(Protocol.STREAM_BUFFER_SIZE)
                    while (true) {
                        val n = inp.read(buf)
                        if (n <= 0) break
                        out.write(buf, 0, n)
                    }
                }
            } ?: throw IOException("Failed to open MediaStore output stream")

            values.clear()
            values.put(MediaStore.Downloads.IS_PENDING, 0)
            resolver.update(uri, values, null, null)
            return "Downloads/LanShare/$fileName"
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "LanShare")
            if (!dir.exists()) dir.mkdirs()
            val target = uniqueFile(File(dir, fileName))
            if (!tempFile.renameTo(target)) {
                tempFile.copyTo(target, overwrite = true)
            }
            return target.absolutePath
        }
    }

    private fun uniqueFile(file: File): File {
        if (!file.exists()) return file
        val name = file.nameWithoutExtension
        val ext = file.extension
        var idx = 1
        while (true) {
            val candidate = if (ext.isEmpty()) File(file.parentFile, "$name ($idx)") else File(file.parentFile, "$name ($idx).$ext")
            if (!candidate.exists()) return candidate
            idx++
        }
    }

    private fun sanitizeFileName(name: String): String {
        val base = File(name).name.ifEmpty { "download.bin" }
        return base.replace(Regex("[\\\\/:*?\"<>|\\x00-\\x1F]"), "_")
    }

    private fun findHeaderEnd(buf: ByteArray, length: Int): Int {
        for (i in 0..(length - 4)) {
            if (buf[i] == '\r'.code.toByte() &&
                buf[i + 1] == '\n'.code.toByte() &&
                buf[i + 2] == '\r'.code.toByte() &&
                buf[i + 3] == '\n'.code.toByte()
            ) {
                return i
            }
        }
        return -1
    }
}
