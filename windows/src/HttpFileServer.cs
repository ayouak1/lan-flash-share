using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanFlashShare
{
    public class HttpFileServer : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Dictionary<string, SharedFileEntry> _files = new Dictionary<string, SharedFileEntry>();
        private readonly List<SharedFileEntry> _fileList = new List<SharedFileEntry>();
        private readonly ChatStore _chat = new ChatStore();
        private int _nextFid = 1;

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private int _port;

        public int Port
        {
            get { return _port; }
        }

        public ChatStore Chat
        {
            get { return _chat; }
        }

        public void Start(int preferredPort = Protocol.DefaultHttpPort)
        {
            if (_listener != null) return;

            try
            {
                _listener = new TcpListener(IPAddress.Any, preferredPort);
                _listener.Start(128);
            }
            catch
            {
                _listener = new TcpListener(IPAddress.Any, 0);
                _listener.Start(128);
            }

            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            var acceptTask = Task.Run(delegate { AcceptLoopAsync(_cts.Token); });
            GC.KeepAlive(acceptTask);
        }

        public void Stop()
        {
            if (_cts != null)
            {
                _cts.Cancel();
                _cts.Dispose();
                _cts = null;
            }
            if (_listener != null)
            {
                try { _listener.Stop(); } catch { }
                _listener = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        public void AddFiles(IEnumerable<string> paths)
        {
            lock (_lock)
            {
                HashSet<string> existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _fileList.Count; i++)
                {
                    existingPaths.Add(_fileList[i].FullPath);
                }

                foreach (string rawPath in paths)
                {
                    if (string.IsNullOrEmpty(rawPath)) continue;
                    string fullPath = Path.GetFullPath(rawPath);
                    if (Directory.Exists(fullPath))
                    {
                        string[] dirFiles = Directory.GetFiles(fullPath, "*", SearchOption.AllDirectories);
                        for (int j = 0; j < dirFiles.Length; j++)
                        {
                            AddSingleFileLocked(dirFiles[j], existingPaths);
                        }
                    }
                    else if (File.Exists(fullPath))
                    {
                        AddSingleFileLocked(fullPath, existingPaths);
                    }
                }
            }
        }

        private void AddSingleFileLocked(string fullPath, HashSet<string> existingPaths)
        {
            if (existingPaths.Contains(fullPath)) return;
            try
            {
                FileInfo fi = new FileInfo(fullPath);
                if (!fi.Exists) return;
                string fid = (_nextFid++).ToString();
                SharedFileEntry entry = new SharedFileEntry
                {
                    Fid = fid,
                    Name = fi.Name,
                    FullPath = fullPath,
                    Size = fi.Length
                };
                _files[fid] = entry;
                _fileList.Add(entry);
                existingPaths.Add(fullPath);
            }
            catch
            {
                // Ignore inaccessible files
            }
        }

        public void RemoveByFid(string fid)
        {
            lock (_lock)
            {
                SharedFileEntry entry;
                if (_files.TryGetValue(fid, out entry))
                {
                    _files.Remove(fid);
                    _fileList.Remove(entry);
                }
            }
        }

        public void ClearFiles()
        {
            lock (_lock)
            {
                _files.Clear();
                _fileList.Clear();
            }
        }

        public List<SharedFileEntry> GetSharedFilesSnapshot()
        {
            lock (_lock)
            {
                return new List<SharedFileEntry>(_fileList);
            }
        }

        public void GetStats(out int count, out long totalSize)
        {
            lock (_lock)
            {
                count = _fileList.Count;
                long sum = 0;
                for (int i = 0; i < _fileList.Count; i++)
                {
                    sum += _fileList[i].Size;
                }
                totalSize = sum;
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    var clientTask = Task.Run(delegate { HandleClientAsync(client, ct); });
                    GC.KeepAlive(clientTask);
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            try
            {
                client.NoDelay = true;
                client.SendBufferSize = Protocol.SocketBufferSize;
                client.ReceiveBufferSize = 64 * 1024;
                client.SendTimeout = 30000;
                client.ReceiveTimeout = 15000;

                using (client)
                using (NetworkStream netStream = client.GetStream())
                {
                    byte[] initialBuf = new byte[8192];
                    int initialTotal = 0;
                    int headerEnd = -1;
                    while (initialTotal < initialBuf.Length)
                    {
                        int n = await netStream.ReadAsync(initialBuf, initialTotal, initialBuf.Length - initialTotal, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        initialTotal += n;
                        for (int i = Math.Max(0, initialTotal - n - 3); i <= initialTotal - 4; i++)
                        {
                            if (initialBuf[i] == '\r' && initialBuf[i + 1] == '\n' && initialBuf[i + 2] == '\r' && initialBuf[i + 3] == '\n')
                            {
                                headerEnd = i;
                                break;
                            }
                        }
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) return;

                    string requestHeader = Encoding.ASCII.GetString(initialBuf, 0, headerEnd);
                    string[] lines = requestHeader.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;

                    string[] requestLine = lines[0].Split(' ');
                    if (requestLine.Length < 2) return;

                    string method = requestLine[0].ToUpperInvariant();
                    string path = requestLine[1];
                    int qIdx = path.IndexOf('?');
                    if (qIdx >= 0) path = path.Substring(0, qIdx);

                    string rangeHeader = null;
                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (lines[i].StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        {
                            rangeHeader = lines[i].Substring(6).Trim();
                        }
                        else if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(lines[i].Substring(15).Trim(), out contentLength);
                        }
                    }

                    if (path == "/manifest" && (method == "GET" || method == "HEAD"))
                    {
                        await SendManifestAsync(netStream, method == "HEAD").ConfigureAwait(false);
                        return;
                    }

                    if (path == "/chat" && (method == "GET" || method == "HEAD"))
                    {
                        await SendChatAsync(netStream, method == "HEAD").ConfigureAwait(false);
                        return;
                    }

                    if (path == "/chat" && method == "POST")
                    {
                        byte[] bodyBytes = await ReadBodyAsync(netStream, initialBuf, headerEnd + 4, initialTotal, contentLength, ct).ConfigureAwait(false);
                        string bodyText = Encoding.UTF8.GetString(bodyBytes);
                        ChatSyncPayload payload = Protocol.FromJson<ChatSyncPayload>(bodyText);
                        if (payload != null && payload.Messages != null)
                        {
                            _chat.MergeMessages(payload.Messages);
                        }
                        await SendSimpleResponseAsync(netStream, "200 OK", "application/json", "{\"ok\":true}").ConfigureAwait(false);
                        return;
                    }

                    if (path.StartsWith("/file/", StringComparison.Ordinal) && (method == "GET" || method == "HEAD"))
                    {
                        string fid = path.Substring("/file/".Length).Trim('/');
                        await SendFileAsync(netStream, fid, rangeHeader, method == "HEAD", ct).ConfigureAwait(false);
                        return;
                    }

                    await SendSimpleResponseAsync(netStream, "404 Not Found", "text/plain", "Not Found").ConfigureAwait(false);
                }
            }
            catch
            {
                // Client disconnected or socket reset
            }
        }

        private static async Task<byte[]> ReadBodyAsync(
            NetworkStream stream,
            byte[] initialBuf,
            int bodyStart,
            int initialTotal,
            int contentLength,
            CancellationToken ct)
        {
            if (contentLength <= 0 || contentLength > 16 * 1024 * 1024)
            {
                return new byte[0];
            }
            byte[] body = new byte[contentLength];
            int already = Math.Min(contentLength, Math.Max(0, initialTotal - bodyStart));
            if (already > 0)
            {
                Buffer.BlockCopy(initialBuf, bodyStart, body, 0, already);
            }
            int offset = already;
            while (offset < contentLength)
            {
                int n = await stream.ReadAsync(body, offset, contentLength - offset, ct).ConfigureAwait(false);
                if (n <= 0) break;
                offset += n;
            }
            if (offset < contentLength)
            {
                byte[] trimmed = new byte[offset];
                Buffer.BlockCopy(body, 0, trimmed, 0, offset);
                return trimmed;
            }
            return body;
        }

        private async Task SendChatAsync(NetworkStream stream, bool headOnly)
        {
            ChatSyncPayload resp = new ChatSyncPayload
            {
                Messages = _chat.GetSnapshot()
            };
            string json = Protocol.ToJson(resp);
            byte[] body = Encoding.UTF8.GetBytes(json);

            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            sb.Append("Connection: close\r\n\r\n");
            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            if (!headOnly && body.Length > 0)
            {
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private async Task SendManifestAsync(NetworkStream stream, bool headOnly)
        {
            ManifestResponse resp = new ManifestResponse();
            resp.Files = new List<SharedFileDto>();

            lock (_lock)
            {
                for (int i = 0; i < _fileList.Count; i++)
                {
                    SharedFileEntry e = _fileList[i];
                    resp.Files.Add(new SharedFileDto
                    {
                        Fid = e.Fid,
                        Name = e.Name,
                        Size = e.Size
                    });
                }
            }

            string json = Protocol.ToJson(resp);
            byte[] body = Encoding.UTF8.GetBytes(json);

            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            sb.Append("Connection: close\r\n\r\n");
            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            if (!headOnly && body.Length > 0)
            {
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private async Task SendFileAsync(NetworkStream netStream, string fid, string rangeHeader, bool headOnly, CancellationToken ct)
        {
            SharedFileEntry entry;
            lock (_lock)
            {
                _files.TryGetValue(fid, out entry);
            }

            if (entry == null || !File.Exists(entry.FullPath))
            {
                await SendSimpleResponseAsync(netStream, "404 Not Found", "text/plain", "File Not Found").ConfigureAwait(false);
                return;
            }

            FileInfo fi = new FileInfo(entry.FullPath);
            long fileSize = fi.Length;
            long start = 0;
            long end = fileSize > 0 ? fileSize - 1 : 0;
            bool isPartial = false;

            if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                string spec = rangeHeader.Substring(6).Trim();
                int dash = spec.IndexOf('-');
                if (dash >= 0)
                {
                    string s1 = spec.Substring(0, dash).Trim();
                    string s2 = spec.Substring(dash + 1).Trim();

                    long parsedStart = 0;
                    long parsedEnd = fileSize - 1;
                    bool ok = true;

                    if (s1.Length > 0)
                    {
                        ok = long.TryParse(s1, out parsedStart);
                        if (ok && s2.Length > 0)
                        {
                            ok = long.TryParse(s2, out parsedEnd);
                        }
                    }
                    else if (s2.Length > 0)
                    {
                        long suffix;
                        ok = long.TryParse(s2, out suffix);
                        if (ok)
                        {
                            parsedStart = Math.Max(0, fileSize - suffix);
                            parsedEnd = fileSize - 1;
                        }
                    }
                    else
                    {
                        ok = false;
                    }

                    if (!ok || fileSize == 0 || parsedStart < 0 || parsedStart >= fileSize || parsedEnd < parsedStart)
                    {
                        string errHeader = string.Format(
                            "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{0}\r\nConnection: close\r\n\r\n",
                            fileSize);
                        byte[] errBytes = Encoding.ASCII.GetBytes(errHeader);
                        await netStream.WriteAsync(errBytes, 0, errBytes.Length, ct).ConfigureAwait(false);
                        return;
                    }

                    start = parsedStart;
                    end = Math.Min(parsedEnd, fileSize - 1);
                    isPartial = true;
                }
            }

            long contentLength = fileSize == 0 ? 0 : (end - start + 1);
            string encodedName = Uri.EscapeDataString(entry.Name);

            StringBuilder sb = new StringBuilder();
            sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/octet-stream\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            sb.AppendFormat("Content-Length: {0}\r\n", contentLength);
            if (isPartial)
            {
                sb.AppendFormat("Content-Range: bytes {0}-{1}/{2}\r\n", start, end, fileSize);
            }
            sb.AppendFormat("Content-Disposition: attachment; filename*=UTF-8''{0}\r\n", encodedName);
            sb.Append("Connection: close\r\n\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await netStream.WriteAsync(headerBytes, 0, headerBytes.Length, ct).ConfigureAwait(false);

            if (headOnly || contentLength == 0)
            {
                await netStream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            using (FileStream fs = new FileStream(
                entry.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                Protocol.StreamBufferSize,
                FileOptions.SequentialScan))
            {
                if (start > 0) fs.Seek(start, SeekOrigin.Begin);

                byte[] buffer = new byte[Protocol.StreamBufferSize];
                long remaining = contentLength;
                while (remaining > 0 && !ct.IsCancellationRequested)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = await fs.ReadAsync(buffer, 0, toRead, ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    await netStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                    remaining -= read;
                }
            }
            await netStream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task SendSimpleResponseAsync(NetworkStream stream, string status, string contentType, string bodyText)
        {
            byte[] body = Encoding.UTF8.GetBytes(bodyText);
            string headers = string.Format(
                "HTTP/1.1 {0}\r\nContent-Type: {1}; charset=utf-8\r\nContent-Length: {2}\r\nConnection: close\r\n\r\n",
                status, contentType, body.Length);
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }
}
