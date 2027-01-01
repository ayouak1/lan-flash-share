using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LanFlashShare
{
    public class MainForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly HttpFileServer _server;
        private readonly UdpDiscovery _discovery;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly Dictionary<string, long> _remoteFirstSeen = new Dictionary<string, long>();

        private WebView2 _webView;
        private bool _webReady;
        private string _downloadDir;
        private int _peerCount;
        private List<RemoteFileItem> _remoteItems = new List<RemoteFileItem>();
        private List<ChatMessage> _chatMessages = new List<ChatMessage>();
        private readonly Queue<RemoteFileItem> _downloadQueue = new Queue<RemoteFileItem>();
        private readonly HashSet<string> _queuedKeys = new HashSet<string>();
        private int _queueTotalCount;
        private int _queueCompletedCount;
        private CancellationTokenSource _downloadCts;
        private bool _isDownloading;
        private readonly string[] _startupArgs;
        private readonly CancellationTokenSource _pipeCts = new CancellationTokenSource();

        public MainForm(string[] startupArgs = null)
        {
            _startupArgs = startupArgs;
            _downloadDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            if (!Directory.Exists(_downloadDir))
            {
                _downloadDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            }

            _server = new HttpFileServer();
            _discovery = new UdpDiscovery(_server, true);
            _discovery.RemoteFilesUpdated += OnRemoteFilesUpdated;
            _discovery.PeerCountUpdated += OnPeerCountUpdated;
            _server.Chat.MessagesChanged += OnChatMessagesChanged;

            InitializeUi();

            _server.Start(Protocol.DefaultHttpPort);
            _discovery.Start();
            StartSingleInstancePipeServer();
            if (_startupArgs != null && _startupArgs.Length > 0)
            {
                AddExternalFiles(_startupArgs);
            }
        }

        private void StartSingleInstancePipeServer()
        {
            Task.Run(async delegate
            {
                while (!_pipeCts.IsCancellationRequested)
                {
                    try
                    {
                        using (NamedPipeServerStream server = new NamedPipeServerStream(
                            Program.PipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous))
                        {
                            await server.WaitForConnectionAsync(_pipeCts.Token);
                            using (StreamReader reader = new StreamReader(server, Encoding.UTF8))
                            {
                                string body = await reader.ReadToEndAsync();
                                if (!IsDisposed && !string.IsNullOrEmpty(body))
                                {
                                    BeginInvoke(new Action(delegate
                                    {
                                        if (WindowState == FormWindowState.Minimized)
                                        {
                                            WindowState = FormWindowState.Normal;
                                        }
                                        Activate();
                                        if (body != "__ACTIVATE__")
                                        {
                                            string[] paths = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                                            AddExternalFiles(paths);
                                        }
                                    }));
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(200);
                    }
                }
            });
        }

        private void AddExternalFiles(string[] paths)
        {
            if (paths == null || paths.Length == 0) return;
            List<string> valid = new List<string>();
            foreach (string p in paths)
            {
                if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                {
                    valid.Add(p);
                }
            }
            if (valid.Count > 0)
            {
                _server.AddFiles(valid.ToArray());
                PushShared();
                _discovery.BroadcastNow();
                PostToWeb(new { type = "toast", text = string.Format("已通过右键发送加入 {0} 个项目", valid.Count) });
            }
        }

        private void InitializeUi()
        {
            Text = "局域网极速快传 · 完全匿名";
            Size = new Size(1160, 720);
            MinimumSize = new Size(880, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(7, 11, 20);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            try
            {
                int dark = 1;
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
            }
            catch { }

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(7, 11, 20)
            };
            Controls.Add(_webView);

            InitWebViewAsync();
        }

        private async void InitWebViewAsync()
        {
            try
            {
                string userData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LanShare",
                    "WebView2Cache");
                Directory.CreateDirectory(userData);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userData);
                await _webView.EnsureCoreWebView2Async(env);

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.WebMessageReceived += OnWebMessageReceived;

                _webView.NavigateToString(WebUiHtml.GetHtml());
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "无法初始化 Edge WebView2 运行时，请确认系统已安装 Microsoft Edge WebView2。\n\n" + ex.Message,
                    "初始化失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void PostToWeb(object payload)
        {
            if (!_webReady || IsDisposed || _webView == null || _webView.CoreWebView2 == null) return;
            try
            {
                string json = _json.Serialize(payload);
                _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                Dictionary<string, object> msg = _json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
                if (msg == null || !msg.ContainsKey("action")) return;
                string action = Convert.ToString(msg["action"]);

                switch (action)
                {
                    case "ready":
                        _webReady = true;
                        PushInitState();
                        break;
                    case "pickFiles":
                        PickFiles();
                        break;
                    case "pickFolder":
                        PickFolder();
                        break;
                    case "clearShare":
                        _server.ClearFiles();
                        PushShared();
                        _discovery.BroadcastNow();
                        break;
                    case "removeShare":
                        if (msg.ContainsKey("fid"))
                        {
                            _server.RemoveByFid(Convert.ToString(msg["fid"]));
                            PushShared();
                            _discovery.BroadcastNow();
                        }
                        break;
                    case "dropFiles":
                        HandleDropFiles(e);
                        break;
                    case "pasteClipboard":
                        HandlePasteClipboard();
                        break;
                    case "refreshDiscovery":
                        _discovery.SendDiscoverProbe();
                        PostToWeb(new { type = "toast", text = "已发送局域网探测脉冲" });
                        break;
                    case "pickDownloadDir":
                        PickDownloadDir();
                        break;
                    case "openDownloadDir":
                        if (Directory.Exists(_downloadDir))
                        {
                            Process.Start("explorer.exe", _downloadDir);
                        }
                        break;
                    case "downloadOne":
                        DownloadSingle(msg);
                        break;
                    case "downloadAll":
                        if (_remoteItems.Count > 0)
                        {
                            EnqueueDownloads(_remoteItems);
                        }
                        break;
                    case "cancelDownload":
                        _downloadQueue.Clear();
                        _queuedKeys.Clear();
                        if (_downloadCts != null) _downloadCts.Cancel();
                        break;
                    case "copyImage":
                        CopyRemoteImage(msg);
                        break;
                    case "clipboardPngBase64":
                        HandleClipboardPngBase64(msg);
                        break;
                    case "sendChat":
                        SendChat(msg);
                        break;
                    case "copyText":
                        if (msg.ContainsKey("text"))
                        {
                            string txt = Convert.ToString(msg["text"]) ?? string.Empty;
                            if (!string.IsNullOrEmpty(txt))
                            {
                                Clipboard.SetText(txt);
                            }
                        }
                        break;
                }
            }
            catch { }
        }

        private void PushInitState()
        {
            string defaultNick = "匿名-" + (_discovery.NodeId.Length >= 4 ? _discovery.NodeId.Substring(0, 4) : _discovery.NodeId);
            PostToWeb(new
            {
                type = "init",
                nodeId = _discovery.NodeId,
                defaultNick = defaultNick,
                port = _server.Port,
                dirShort = Path.GetFileName(_downloadDir) ?? _downloadDir,
                peerCount = _peerCount,
                shared = BuildSharedDto(),
                remote = BuildRemoteDto(),
                chat = BuildChatDto(_chatMessages)
            });
        }

        private object[] BuildSharedDto()
        {
            List<SharedFileEntry> files = _server.GetSharedFilesSnapshot();
            object[] arr = new object[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                SharedFileEntry f = files[i];
                arr[i] = new
                {
                    fid = f.Fid,
                    name = f.Name,
                    path = f.FullPath,
                    sizeText = Protocol.FormatSize(f.Size)
                };
            }
            return arr;
        }

        private object[] BuildRemoteDto()
        {
            object[] arr = new object[_remoteItems.Count];
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < _remoteItems.Count; i++)
            {
                RemoteFileItem r = _remoteItems[i];
                long ts;
                if (!_remoteFirstSeen.TryGetValue(r.UniqueKey, out ts))
                {
                    ts = now + i;
                    _remoteFirstSeen[r.UniqueKey] = ts;
                }
                arr[i] = new
                {
                    fid = r.Fid,
                    ip = r.Ip,
                    port = r.Port,
                    name = r.Name,
                    sizeText = Protocol.FormatSize(r.Size),
                    ts = ts
                };
            }
            return arr;
        }

        private object[] BuildChatDto(List<ChatMessage> list)
        {
            object[] arr = new object[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                ChatMessage m = list[i];
                arr[i] = new
                {
                    id = m.Id,
                    senderId = m.SenderId,
                    senderName = m.SenderName,
                    text = m.Text,
                    ts = m.Ts
                };
            }
            return arr;
        }

        private void PushShared()
        {
            PostToWeb(new { type = "shared", items = BuildSharedDto() });
        }

        private void PickFiles()
        {
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Multiselect = true;
                ofd.Title = "选择要匿名广播的文件";
                if (ofd.ShowDialog(this) == DialogResult.OK && ofd.FileNames.Length > 0)
                {
                    _server.AddFiles(ofd.FileNames);
                    PushShared();
                    _discovery.BroadcastNow();
                }
            }
        }

        private void PickFolder()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "选择要匿名广播的文件夹";
                if (fbd.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(fbd.SelectedPath))
                {
                    _server.AddFiles(new[] { fbd.SelectedPath });
                    PushShared();
                    _discovery.BroadcastNow();
                }
            }
        }

        private void PickDownloadDir()
        {
            using (FolderBrowserDialog fbd = new FolderBrowserDialog())
            {
                fbd.Description = "选择下载保存目录";
                fbd.SelectedPath = _downloadDir;
                if (fbd.ShowDialog(this) == DialogResult.OK && Directory.Exists(fbd.SelectedPath))
                {
                    _downloadDir = fbd.SelectedPath;
                    PostToWeb(new
                    {
                        type = "dir",
                        dirShort = Path.GetFileName(_downloadDir) ?? _downloadDir
                    });
                    PostToWeb(new
                    {
                        type = "progress",
                        text = "保存目录已切换至: " + _downloadDir,
                        speedText = "0.0 MB/s",
                        pct = 0,
                        mbps = 0.0,
                        active = false
                    });
                }
            }
        }

        private void HandleDropFiles(CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (e.AdditionalObjects == null || e.AdditionalObjects.Count == 0) return;
            List<string> paths = new List<string>();
            foreach (object obj in e.AdditionalObjects)
            {
                CoreWebView2File file = obj as CoreWebView2File;
                if (file != null && !string.IsNullOrEmpty(file.Path))
                {
                    paths.Add(file.Path);
                }
            }
            if (paths.Count > 0)
            {
                _server.AddFiles(paths.ToArray());
                PushShared();
                _discovery.BroadcastNow();
                PostToWeb(new { type = "toast", text = string.Format("已广播 {0} 个项目", paths.Count) });
            }
        }

        private void HandlePasteClipboard()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    StringCollection sc = Clipboard.GetFileDropList();
                    List<string> paths = new List<string>();
                    foreach (string s in sc)
                    {
                        if (!string.IsNullOrEmpty(s)) paths.Add(s);
                    }
                    if (paths.Count > 0)
                    {
                        _server.AddFiles(paths.ToArray());
                        PushShared();
                        _discovery.BroadcastNow();
                        PostToWeb(new { type = "toast", text = string.Format("已粘贴广播 {0} 个文件", paths.Count) });
                        return;
                    }
                }
                if (Clipboard.ContainsImage())
                {
                    using (Image img = Clipboard.GetImage())
                    {
                        if (img != null)
                        {
                            string tmpDir = Path.Combine(Path.GetTempPath(), "LanSharePaste");
                            Directory.CreateDirectory(tmpDir);
                            string fn = string.Format("Paste_{0}.png", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                            string full = Path.Combine(tmpDir, fn);
                            img.Save(full, ImageFormat.Png);
                            _server.AddFiles(new[] { full });
                            PushShared();
                            _discovery.BroadcastNow();
                            PostToWeb(new { type = "toast", text = "已将剪贴板截图加入广播: " + fn });
                            return;
                        }
                    }
                }
                PostToWeb(new { type = "toast", text = "剪贴板中没有文件或图片" });
            }
            catch (Exception ex)
            {
                PostToWeb(new { type = "toast", text = "粘贴失败: " + ex.Message });
            }
        }

        private RemoteFileItem FindRemoteItem(Dictionary<string, object> msg)
        {
            string fid = msg.ContainsKey("fid") ? Convert.ToString(msg["fid"]) : string.Empty;
            string ip = msg.ContainsKey("ip") ? Convert.ToString(msg["ip"]) : string.Empty;
            int port = msg.ContainsKey("port") ? Convert.ToInt32(msg["port"]) : 0;
            for (int i = 0; i < _remoteItems.Count; i++)
            {
                RemoteFileItem r = _remoteItems[i];
                if (r.Fid == fid && r.Ip == ip && r.Port == port) return r;
            }
            return null;
        }

        private void DownloadSingle(Dictionary<string, object> msg)
        {
            RemoteFileItem target = FindRemoteItem(msg);
            if (target != null)
            {
                EnqueueDownloads(new List<RemoteFileItem> { target });
            }
        }

        private void EnqueueDownloads(IList<RemoteFileItem> items)
        {
            if (items == null || items.Count == 0) return;
            if (!_isDownloading)
            {
                _downloadQueue.Clear();
                _queuedKeys.Clear();
                _queueCompletedCount = 0;
                _queueTotalCount = 0;
            }

            int added = 0;
            for (int i = 0; i < items.Count; i++)
            {
                RemoteFileItem item = items[i];
                if (item == null || _queuedKeys.Contains(item.UniqueKey)) continue;
                _downloadQueue.Enqueue(item);
                _queuedKeys.Add(item.UniqueKey);
                _queueTotalCount++;
                added++;
            }

            if (added == 0)
            {
                PostToWeb(new { type = "toast", text = "所选文件已在下载队列中" });
                return;
            }

            if (_isDownloading)
            {
                PostToWeb(new
                {
                    type = "toast",
                    text = string.Format("已追加 {0} 个文件到下载队列 ({1}/{2})", added, _queueCompletedCount + 1, _queueTotalCount)
                });
                return;
            }

            RunDownloadWorkerAsync();
        }

        private async void RunDownloadWorkerAsync()
        {
            if (_isDownloading || _downloadQueue.Count == 0) return;
            _isDownloading = true;
            _downloadCts = new CancellationTokenSource();
            CancellationToken ct = _downloadCts.Token;

            try
            {
                while (_downloadQueue.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    RemoteFileItem item = _downloadQueue.Dequeue();
                    int index = _queueCompletedCount + 1;

                    await MultiDownloader.DownloadFileAsync(
                        item,
                        _downloadDir,
                        delegate(long done, long total, double speed)
                        {
                            if (IsDisposed) return;
                            try
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    int pct = total > 0 ? (int)Math.Min(100, (done * 100L) / total) : 100;
                                    double mbps = speed / (1024.0 * 1024.0);
                                    PostToWeb(new
                                    {
                                        type = "progress",
                                        text = string.Format("[{0}/{1}] {2} — {3} / {4}",
                                            index, _queueTotalCount, item.Name, Protocol.FormatSize(done), Protocol.FormatSize(total)),
                                        speedText = Protocol.FormatSpeed(speed),
                                        pct = pct,
                                        mbps = mbps,
                                        active = true
                                    });
                                }));
                            }
                            catch { }
                        },
                        ct);

                    _queuedKeys.Remove(item.UniqueKey);
                    _queueCompletedCount++;
                }

                PostToWeb(new
                {
                    type = "progress",
                    text = string.Format("下载完成 ({0} 项) · 已保存至 {1}", _queueCompletedCount, _downloadDir),
                    speedText = "0.0 MB/s",
                    pct = 100,
                    mbps = 0.0,
                    active = false
                });
                PostToWeb(new { type = "toast", text = string.Format("下载完成 ({0} 项)！", _queueCompletedCount) });
            }
            catch (OperationCanceledException)
            {
                PostToWeb(new
                {
                    type = "progress",
                    text = "下载已取消",
                    speedText = "0.0 MB/s",
                    pct = 0,
                    mbps = 0.0,
                    active = false
                });
            }
            catch (Exception ex)
            {
                PostToWeb(new
                {
                    type = "progress",
                    text = "下载失败: " + ex.Message,
                    speedText = "0.0 MB/s",
                    pct = 0,
                    mbps = 0.0,
                    active = false
                });
            }
            finally
            {
                _downloadQueue.Clear();
                _queuedKeys.Clear();
                _isDownloading = false;
                if (_downloadCts != null)
                {
                    _downloadCts.Dispose();
                    _downloadCts = null;
                }
            }
        }

        private async void CopyRemoteImage(Dictionary<string, object> msg)
        {
            RemoteFileItem item = FindRemoteItem(msg);
            if (item == null || !Protocol.IsImageFile(item.Name)) return;
            PostToWeb(new { type = "toast", text = "正在加载图片到剪贴板..." });
            try
            {
                byte[] bytes = await FetchRemoteImageBytesAsync(item);
                try
                {
                    using (MemoryStream imgStream = new MemoryStream(bytes))
                    using (Image raw = Image.FromStream(imgStream))
                    using (Bitmap bmp = new Bitmap(raw))
                    {
                        Clipboard.SetDataObject(new Bitmap(bmp), true, 10, 50);
                        PostToWeb(new { type = "toast", text = "已复制图片到剪贴板: " + item.Name });
                        return;
                    }
                }
                catch
                {
                    string ext = (Path.GetExtension(item.Name) ?? string.Empty).ToLowerInvariant();
                    string mime = ext == ".webp" ? "image/webp" :
                                  ext == ".gif" ? "image/gif" :
                                  ext == ".png" ? "image/png" :
                                  (ext == ".heic" || ext == ".heif") ? "image/heic" : "image/jpeg";
                    string dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
                    PostToWeb(new
                    {
                        type = "decodeToPng",
                        name = item.Name,
                        dataUrl = dataUrl
                    });
                }
            }
            catch (Exception ex)
            {
                PostToWeb(new { type = "toast", text = "复制图片失败: " + ex.Message });
            }
        }

        private void HandleClipboardPngBase64(Dictionary<string, object> msg)
        {
            string name = msg.ContainsKey("name") ? Convert.ToString(msg["name"]) : string.Empty;
            bool ok = msg.ContainsKey("ok") && Convert.ToBoolean(msg["ok"]);
            if (!ok)
            {
                string err = msg.ContainsKey("error") ? Convert.ToString(msg["error"]) : "无法解码该图片格式";
                PostToWeb(new { type = "toast", text = "复制图片失败: " + err });
                return;
            }
            try
            {
                string b64 = msg.ContainsKey("base64") ? Convert.ToString(msg["base64"]) : string.Empty;
                byte[] pngBytes = Convert.FromBase64String(b64);
                using (MemoryStream ms = new MemoryStream(pngBytes))
                using (Image raw = Image.FromStream(ms))
                {
                    Clipboard.SetDataObject(new Bitmap(raw), true, 10, 50);
                    PostToWeb(new { type = "toast", text = "已复制图片到剪贴板: " + name });
                }
            }
            catch (Exception ex)
            {
                PostToWeb(new { type = "toast", text = "复制图片失败: " + ex.Message });
            }
        }

        private static Task<byte[]> FetchRemoteImageBytesAsync(RemoteFileItem item)
        {
            return Task.Run(delegate
            {
                string url = string.Format("http://{0}:{1}/file/{2}", item.Ip, item.Port, Uri.EscapeDataString(item.Fid));
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms, 262144);
                    return ms.ToArray();
                }
            });
        }

        private async void SendChat(Dictionary<string, object> msg)
        {
            string nick = msg.ContainsKey("nick") ? Convert.ToString(msg["nick"]) : string.Empty;
            string text = msg.ContainsKey("text") ? Convert.ToString(msg["text"]) : string.Empty;
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                await _discovery.SendChatMessageAsync(nick, text);
            }
            catch { }
        }

        private void OnRemoteFilesUpdated(List<RemoteFileItem> items)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<List<RemoteFileItem>>(OnRemoteFilesUpdated), items); }
                catch { }
                return;
            }
            _remoteItems = items ?? new List<RemoteFileItem>();
            PostToWeb(new { type = "remote", items = BuildRemoteDto() });
        }

        private void OnPeerCountUpdated(int count)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<int>(OnPeerCountUpdated), count); }
                catch { }
                return;
            }
            _peerCount = count;
            PostToWeb(new { type = "peers", count = count });
        }

        private void OnChatMessagesChanged(List<ChatMessage> messages)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<List<ChatMessage>>(OnChatMessagesChanged), messages); }
                catch { }
                return;
            }
            _chatMessages = messages ?? new List<ChatMessage>();
            PostToWeb(new { type = "chat", items = BuildChatDto(_chatMessages) });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _pipeCts.Cancel();
            if (_downloadCts != null) _downloadCts.Cancel();
            _discovery.Dispose();
            _server.Dispose();
            base.OnFormClosing(e);
        }
    }
}
