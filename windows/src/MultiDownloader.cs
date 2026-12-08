using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanFlashShare
{
    public static class MultiDownloader
    {
        private static async Task<int> ReadWithTimeoutAsync(NetworkStream stream, byte[] buf, int offset, int count, int timeoutMs, CancellationToken ct)
        {
            Task<int> readTask = stream.ReadAsync(buf, offset, count, ct);
            Task delayTask = Task.Delay(timeoutMs, ct);
            Task done = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
            if (done != readTask)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("Socket read timeout");
            }
            return await readTask.ConfigureAwait(false);
        }

        public static async Task<string> HttpGetStringAsync(string ip, int port, string path, int timeoutMs = 4000)
        {
            using (TcpClient client = new TcpClient())
            {
                client.NoDelay = true;
                Task connectTask = client.ConnectAsync(ip, port);
                Task timeoutTask = Task.Delay(timeoutMs);
                Task completed = await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false);
                if (completed != connectTask) throw new TimeoutException("Connect timeout");
                await connectTask.ConfigureAwait(false);

                using (NetworkStream stream = client.GetStream())
                {
                    string req = string.Format("GET {0} HTTP/1.1\r\nHost: {1}:{2}\r\nConnection: close\r\n\r\n", path, ip, port);
                    byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                    await stream.WriteAsync(reqBytes, 0, reqBytes.Length).ConfigureAwait(false);

                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = await ReadWithTimeoutAsync(stream, buf, 0, buf.Length, timeoutMs, CancellationToken.None).ConfigureAwait(false)) > 0)
                        {
                            ms.Write(buf, 0, n);
                        }
                        byte[] raw = ms.ToArray();
                        int headerEnd = FindHeaderEnd(raw, raw.Length);
                        if (headerEnd < 0) return string.Empty;
                        string headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
                        if (!headerText.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) &&
                            !headerText.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
                        {
                            throw new IOException("HTTP error: " + headerText.Split('\r')[0]);
                        }
                        int bodyStart = headerEnd + 4;
                        return Encoding.UTF8.GetString(raw, bodyStart, raw.Length - bodyStart);
                    }
                }
            }
        }

        public static async Task<string> HttpPostJsonAsync(string ip, int port, string path, string jsonBody, int timeoutMs = 4000)
        {
            using (TcpClient client = new TcpClient())
            {
                client.NoDelay = true;
                Task connectTask = client.ConnectAsync(ip, port);
                Task timeoutTask = Task.Delay(timeoutMs);
                Task completed = await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false);
                if (completed != connectTask) throw new TimeoutException("Connect timeout");
                await connectTask.ConfigureAwait(false);

                using (NetworkStream stream = client.GetStream())
                {
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody ?? "{}");
                    string header = string.Format(
                        "POST {0} HTTP/1.1\r\nHost: {1}:{2}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {3}\r\nConnection: close\r\n\r\n",
                        path, ip, port, bodyBytes.Length);
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
                    if (bodyBytes.Length > 0)
                    {
                        await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length).ConfigureAwait(false);
                    }
                    await stream.FlushAsync().ConfigureAwait(false);

                    using (MemoryStream ms = new MemoryStream())
                    {
                        byte[] buf = new byte[4096];
                        int n;
                        while ((n = await ReadWithTimeoutAsync(stream, buf, 0, buf.Length, timeoutMs, CancellationToken.None).ConfigureAwait(false)) > 0)
                        {
                            ms.Write(buf, 0, n);
                        }
                        byte[] raw = ms.ToArray();
                        int headerEnd = FindHeaderEnd(raw, raw.Length);
                        if (headerEnd < 0) return string.Empty;
                        int bodyStart = headerEnd + 4;
                        return Encoding.UTF8.GetString(raw, bodyStart, raw.Length - bodyStart);
                    }
                }
            }
        }

        public static async Task<string> DownloadFileAsync(
            RemoteFileItem item,
            string destDir,
            Action<long, long, double> onProgress,
            CancellationToken ct)
        {
            if (!Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            string safeName = SanitizeFileName(item.Name);
            string finalPath = GetUniqueFilePath(Path.Combine(destDir, safeName));
            string partPath = finalPath + ".part." + Guid.NewGuid().ToString("N").Substring(0, 6);

            try
            {
                if (item.Size <= 0)
                {
                    using (FileStream fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None)) { }
                    File.Move(partPath, finalPath);
                    if (onProgress != null) onProgress(0, 0, 0);
                    return finalPath;
                }

                // Pre-allocate target file
                using (FileStream fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.SetLength(item.Size);
                }

                int connCount = item.Size >= Protocol.ParallelThresholdBytes ? Protocol.ParallelConnections : 1;
                long chunkSize = item.Size / connCount;

                long downloadedBytes = 0;
                Stopwatch sw = Stopwatch.StartNew();

                CancellationTokenSource progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task progressTask = Task.Run(async delegate
                {
                    while (!progressCts.IsCancellationRequested)
                    {
                        long cur = Interlocked.Read(ref downloadedBytes);
                        double secs = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                        if (onProgress != null)
                        {
                            onProgress(cur, item.Size, cur / secs);
                        }
                        try { await Task.Delay(150, progressCts.Token).ConfigureAwait(false); }
                        catch { break; }
                    }
                });

                List<Task> tasks = new List<Task>(connCount);
                for (int i = 0; i < connCount; i++)
                {
                    long start = i * chunkSize;
                    long end = (i == connCount - 1) ? (item.Size - 1) : ((i + 1) * chunkSize - 1);
                    long s = start;
                    long e = end;
                    tasks.Add(Task.Run(delegate
                    {
                        return DownloadRangeAsync(
                            item.Ip,
                            item.Port,
                            "/file/" + item.Fid,
                            partPath,
                            s,
                            e,
                            delegate(int delta) { Interlocked.Add(ref downloadedBytes, delta); },
                            ct);
                    }, ct));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
                progressCts.Cancel();
                try { await progressTask.ConfigureAwait(false); } catch { }
                progressCts.Dispose();

                sw.Stop();
                double finalSpeed = item.Size / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                if (onProgress != null)
                {
                    onProgress(item.Size, item.Size, finalSpeed);
                }

                // Re-check finalPath uniqueness right before rename
                finalPath = GetUniqueFilePath(Path.Combine(destDir, safeName));
                File.Move(partPath, finalPath);
                return finalPath;
            }
            catch
            {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw;
            }
        }

        private static async Task DownloadRangeAsync(
            string ip,
            int port,
            string path,
            string partPath,
            long start,
            long end,
            Action<int> onBytes,
            CancellationToken ct)
        {
            long expected = end - start + 1;
            using (TcpClient client = new TcpClient())
            {
                client.NoDelay = true;
                client.ReceiveBufferSize = Protocol.SocketBufferSize;
                client.ReceiveTimeout = 30000;
                Task connectTask = client.ConnectAsync(ip, port);
                Task timeoutTask = Task.Delay(5000, ct);
                Task completed = await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false);
                if (completed != connectTask)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Connect timeout");
                }
                await connectTask.ConfigureAwait(false);

                using (NetworkStream netStream = client.GetStream())
                {
                    string req = string.Format(
                        "GET {0} HTTP/1.1\r\nHost: {1}:{2}\r\nRange: bytes={3}-{4}\r\nConnection: close\r\n\r\n",
                        path, ip, port, start, end);
                    byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                    await netStream.WriteAsync(reqBytes, 0, reqBytes.Length, ct).ConfigureAwait(false);

                    byte[] headerBuf = new byte[16384];
                    int filled = 0;
                    int headerEnd = -1;
                    while (filled < headerBuf.Length)
                    {
                        int n = await ReadWithTimeoutAsync(netStream, headerBuf, filled, headerBuf.Length - filled, 15000, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        filled += n;
                        headerEnd = FindHeaderEnd(headerBuf, filled);
                        if (headerEnd >= 0) break;
                    }

                    if (headerEnd < 0) throw new IOException("Invalid HTTP response header");

                    string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                    bool is206 = headerText.StartsWith("HTTP/1.1 206", StringComparison.Ordinal) ||
                                 headerText.StartsWith("HTTP/1.0 206", StringComparison.Ordinal);
                    bool is200 = headerText.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) ||
                                 headerText.StartsWith("HTTP/1.0 200", StringComparison.Ordinal);
                    if (!is206 && !(start == 0 && is200))
                    {
                        throw new IOException("HTTP error: " + headerText.Split('\r')[0]);
                    }

                    using (FileStream fs = new FileStream(
                        partPath,
                        FileMode.Open,
                        FileAccess.Write,
                        FileShare.ReadWrite,
                        Protocol.StreamBufferSize,
                        FileOptions.None))
                    {
                        fs.Seek(start, SeekOrigin.Begin);

                        long written = 0;
                        int bodyOffset = headerEnd + 4;
                        int initialBodyLen = filled - bodyOffset;
                        if (initialBodyLen > 0)
                        {
                            int toWrite = (int)Math.Min(initialBodyLen, expected);
                            await fs.WriteAsync(headerBuf, bodyOffset, toWrite, ct).ConfigureAwait(false);
                            written += toWrite;
                            onBytes(toWrite);
                        }

                        byte[] buffer = new byte[Protocol.StreamBufferSize];
                        while (written < expected && !ct.IsCancellationRequested)
                        {
                            int toRead = (int)Math.Min(buffer.Length, expected - written);
                            int n = await ReadWithTimeoutAsync(netStream, buffer, 0, toRead, 30000, ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            await fs.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                            written += n;
                            onBytes(n);
                        }

                        await fs.FlushAsync(ct).ConfigureAwait(false);
                        if (written != expected)
                        {
                            throw new IOException(string.Format("Incomplete range: {0}/{1}", written, expected));
                        }
                    }
                }
            }
        }

        private static int FindHeaderEnd(byte[] buf, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "download.bin";
            string fileOnly = Path.GetFileName(name);
            if (string.IsNullOrEmpty(fileOnly)) return "download.bin";
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < invalid.Length; i++)
            {
                fileOnly = fileOnly.Replace(invalid[i], '_');
            }
            return fileOnly;
        }

        public static string GetUniqueFilePath(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path);
            string baseName = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            int idx = 1;
            while (true)
            {
                string candidate = Path.Combine(dir, string.Format("{0} ({1}){2}", baseName, idx, ext));
                if (!File.Exists(candidate)) return candidate;
                idx++;
            }
        }
    }
}
