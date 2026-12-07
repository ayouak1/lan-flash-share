using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LanFlashShare
{
    public class MainForm : Form
    {
        private readonly HttpFileServer _server;
        private readonly UdpDiscovery _discovery;
        private readonly string _downloadDir;

        private ListView _lvShare;
        private ListView _lvRemote;
        private Label _lblShareStatus;
        private Label _lblRemoteStatus;
        private Label _lblSpeed;
        private ProgressBar _progressBar;
        private Button _btnDownloadSelected;
        private Button _btnDownloadAll;
        private Button _btnCancelDownload;

        private List<RemoteFileItem> _remoteItems = new List<RemoteFileItem>();
        private CancellationTokenSource _downloadCts;
        private bool _isDownloading;

        public MainForm()
        {
            _downloadDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "LanShare");

            _server = new HttpFileServer();
            _discovery = new UdpDiscovery(_server, true);
            _discovery.RemoteFilesUpdated += OnRemoteFilesUpdated;

            InitializeUi();

            _server.Start(Protocol.DefaultHttpPort);
            _discovery.Start();
            _lblShareStatus.Text = string.Format("未分享文件 · 服务端口: {0}", _server.Port);
        }

        private void InitializeUi()
        {
            Text = "局域网极速快传 · 完全匿名";
            Size = new Size(900, 650);
            MinimumSize = new Size(740, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(241, 245, 249);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(14);
            root.ColumnCount = 1;
            root.RowCount = 4;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 42f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 58f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62f));
            Controls.Add(root);

            // --- Brand Header ---
            Panel brandBar = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6) };
            root.Controls.Add(brandBar, 0, 0);

            PictureBox picBrand = new PictureBox
            {
                Size = new Size(34, 34),
                Location = new Point(2, 4),
                SizeMode = PictureBoxSizeMode.Zoom
            };
            if (Icon != null)
            {
                picBrand.Image = Icon.ToBitmap();
            }
            brandBar.Controls.Add(picBrand);

            Label lblBrandTitle = new Label
            {
                Text = "局域网极速快传",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                Location = new Point(44, 1)
            };
            brandBar.Controls.Add(lblBrandTitle);

            Label lblBrandSub = new Label
            {
                Text = "免登录 · 局域网广播 · 6线程并发",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 8.5f),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(45, 24)
            };
            brandBar.Controls.Add(lblBrandSub);

            Label lblAnonBadge = new Label
            {
                Text = "  完全匿名  ",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(5, 150, 105),
                BackColor = Color.FromArgb(236, 253, 245),
                Padding = new Padding(4, 3, 4, 3),
                Dock = DockStyle.Right
            };
            brandBar.Controls.Add(lblAnonBadge);

            // --- Top: Local Share Panel ---
            Panel sharePanel = CreateCardPanel();
            root.Controls.Add(sharePanel, 0, 1);

            Panel shareHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(4, 4, 4, 4) };
            sharePanel.Controls.Add(shareHeader);

            Label lblShareTitle = new Label
            {
                Text = "本机分享（拖拽文件/文件夹到此处，局域网设备打开即可下载）",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(4, 9)
            };
            shareHeader.Controls.Add(lblShareTitle);

            Button btnClear = CreateFlatButton("清空", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnClear.Dock = DockStyle.Right;
            btnClear.Width = 68;
            btnClear.Click += delegate
            {
                _server.ClearFiles();
                RefreshShareList();
                _discovery.SendBye();
            };

            Button btnAddFolder = CreateFlatButton("+ 文件夹", Color.FromArgb(37, 99, 235), Color.White);
            btnAddFolder.Dock = DockStyle.Right;
            btnAddFolder.Width = 88;
            btnAddFolder.Click += OnAddFolderClick;

            Button btnAddFiles = CreateFlatButton("+ 选择文件", Color.FromArgb(16, 185, 129), Color.White);
            btnAddFiles.Dock = DockStyle.Right;
            btnAddFiles.Width = 100;
            btnAddFiles.Click += OnAddFilesClick;

            shareHeader.Controls.Add(btnClear);
            shareHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            shareHeader.Controls.Add(btnAddFolder);
            shareHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            shareHeader.Controls.Add(btnAddFiles);

            _lblShareStatus = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                Text = string.Format("未分享文件 · 服务端口: {0}", _server.Port),
                ForeColor = Color.FromArgb(100, 116, 139),
                TextAlign = ContentAlignment.MiddleLeft
            };
            sharePanel.Controls.Add(_lblShareStatus);

            _lvShare = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BorderStyle = BorderStyle.FixedSingle,
                AllowDrop = true
            };
            _lvShare.Columns.Add("文件名", 320);
            _lvShare.Columns.Add("大小", 110);
            _lvShare.Columns.Add("本地路径", 360);
            _lvShare.DragEnter += OnShareDragEnter;
            _lvShare.DragDrop += OnShareDragDrop;
            _lvShare.KeyDown += OnShareKeyDown;
            sharePanel.Controls.Add(_lvShare);
            _lvShare.BringToFront();

            // --- Middle: Remote LAN Files Panel ---
            Panel remotePanel = CreateCardPanel();
            root.Controls.Add(remotePanel, 0, 2);

            Panel remoteHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(4, 4, 4, 4) };
            remotePanel.Controls.Add(remoteHeader);

            Label lblRemoteTitle = new Label
            {
                Text = "局域网可下载文件（完全匿名 · 双击或点击下载）",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(4, 9)
            };
            remoteHeader.Controls.Add(lblRemoteTitle);

            Button btnOpenDir = CreateFlatButton("打开下载目录", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnOpenDir.Dock = DockStyle.Right;
            btnOpenDir.Width = 108;
            btnOpenDir.Click += delegate
            {
                if (!Directory.Exists(_downloadDir)) Directory.CreateDirectory(_downloadDir);
                Process.Start("explorer.exe", "\"" + _downloadDir + "\"");
            };

            _btnDownloadAll = CreateFlatButton("全部下载", Color.FromArgb(37, 99, 235), Color.White);
            _btnDownloadAll.Dock = DockStyle.Right;
            _btnDownloadAll.Width = 90;
            _btnDownloadAll.Click += delegate { StartDownloadSelectedOrAll(true); };

            _btnDownloadSelected = CreateFlatButton("下载选中", Color.FromArgb(16, 185, 129), Color.White);
            _btnDownloadSelected.Dock = DockStyle.Right;
            _btnDownloadSelected.Width = 90;
            _btnDownloadSelected.Click += delegate { StartDownloadSelectedOrAll(false); };

            Button btnRefresh = CreateFlatButton("刷新", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnRefresh.Dock = DockStyle.Right;
            btnRefresh.Width = 66;
            btnRefresh.Click += delegate { _discovery.SendDiscoverProbe(); };

            remoteHeader.Controls.Add(btnOpenDir);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(_btnDownloadAll);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(_btnDownloadSelected);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(btnRefresh);

            _lblRemoteStatus = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                Text = "正在监听局域网广播 (UDP 45678)...",
                ForeColor = Color.FromArgb(100, 116, 139),
                TextAlign = ContentAlignment.MiddleLeft
            };
            remotePanel.Controls.Add(_lblRemoteStatus);

            _lvRemote = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BorderStyle = BorderStyle.FixedSingle
            };
            _lvRemote.Columns.Add("文件名", 380);
            _lvRemote.Columns.Add("大小", 120);
            _lvRemote.Columns.Add("来源节点 (匿名)", 260);
            _lvRemote.DoubleClick += delegate { StartDownloadSelectedOrAll(false); };
            remotePanel.Controls.Add(_lvRemote);
            _lvRemote.BringToFront();

            // --- Bottom: Speed & Progress Bar ---
            Panel bottomPanel = CreateCardPanel();
            bottomPanel.Padding = new Padding(10, 8, 10, 8);
            root.Controls.Add(bottomPanel, 0, 3);

            _btnCancelDownload = CreateFlatButton("取消", Color.FromArgb(239, 68, 68), Color.White);
            _btnCancelDownload.Dock = DockStyle.Right;
            _btnCancelDownload.Width = 70;
            _btnCancelDownload.Visible = false;
            _btnCancelDownload.Click += delegate
            {
                if (_downloadCts != null) _downloadCts.Cancel();
            };
            bottomPanel.Controls.Add(_btnCancelDownload);

            _lblSpeed = new Label
            {
                Dock = DockStyle.Top,
                Height = 20,
                Text = string.Format("就绪 · 保存目录: {0}", _downloadDir),
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
            };
            bottomPanel.Controls.Add(_lblSpeed);

            _progressBar = new ProgressBar
            {
                Dock = DockStyle.Bottom,
                Height = 14,
                Minimum = 0,
                Maximum = 1000,
                Value = 0
            };
            bottomPanel.Controls.Add(_progressBar);
        }

        private static Panel CreateCardPanel()
        {
            Panel p = new Panel();
            p.Dock = DockStyle.Fill;
            p.BackColor = Color.White;
            p.Padding = new Padding(12);
            p.Margin = new Padding(0, 0, 0, 8);
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Color.FromArgb(226, 232, 240), 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private static Button CreateFlatButton(string text, Color back, Color fore)
        {
            Button b = new Button();
            b.Text = text;
            b.BackColor = back;
            b.ForeColor = fore;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Cursor = Cursors.Hand;
            b.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            return b;
        }

        private void OnAddFilesClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Multiselect = true;
                dlg.Title = "选择要局域网分享的文件";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _server.AddFiles(dlg.FileNames);
                    RefreshShareList();
                    _discovery.BroadcastNow();
                }
            }
        }

        private void OnAddFolderClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择要局域网分享的文件夹";
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                {
                    _server.AddFiles(new[] { dlg.SelectedPath });
                    RefreshShareList();
                    _discovery.BroadcastNow();
                }
            }
        }

        private void OnShareDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
            }
        }

        private void OnShareDragDrop(object sender, DragEventArgs e)
        {
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0)
            {
                _server.AddFiles(paths);
                RefreshShareList();
                _discovery.BroadcastNow();
            }
        }

        private void OnShareKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete && _lvShare.SelectedItems.Count > 0)
            {
                foreach (ListViewItem item in _lvShare.SelectedItems)
                {
                    string fid = item.Tag as string;
                    if (!string.IsNullOrEmpty(fid)) _server.RemoveByFid(fid);
                }
                RefreshShareList();
                int count;
                long total;
                _server.GetStats(out count, out total);
                if (count == 0) _discovery.SendBye();
                else _discovery.BroadcastNow();
            }
        }

        private void RefreshShareList()
        {
            List<SharedFileEntry> files = _server.GetSharedFilesSnapshot();
            _lvShare.BeginUpdate();
            _lvShare.Items.Clear();
            long totalSize = 0;
            for (int i = 0; i < files.Count; i++)
            {
                SharedFileEntry f = files[i];
                totalSize += f.Size;
                ListViewItem lvi = new ListViewItem(f.Name);
                lvi.SubItems.Add(Protocol.FormatSize(f.Size));
                lvi.SubItems.Add(f.FullPath);
                lvi.Tag = f.Fid;
                _lvShare.Items.Add(lvi);
            }
            _lvShare.EndUpdate();

            _lblShareStatus.Text = files.Count == 0
                ? string.Format("未分享文件 · 服务端口: {0}", _server.Port)
                : string.Format("正在匿名分享 {0} 个文件 (共 {1}) · 服务端口: {2}",
                    files.Count, Protocol.FormatSize(totalSize), _server.Port);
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
            _lvRemote.BeginUpdate();
            _lvRemote.Items.Clear();
            long totalSize = 0;
            for (int i = 0; i < _remoteItems.Count; i++)
            {
                RemoteFileItem item = _remoteItems[i];
                totalSize += item.Size;
                ListViewItem lvi = new ListViewItem(item.Name);
                lvi.SubItems.Add(Protocol.FormatSize(item.Size));
                lvi.SubItems.Add(string.Format("{0}:{1}", item.Ip, item.Port));
                lvi.Tag = item;
                _lvRemote.Items.Add(lvi);
            }
            _lvRemote.EndUpdate();

            _lblRemoteStatus.Text = _remoteItems.Count == 0
                ? "暂未发现局域网分享文件 (确保设备在同一局域网/Wi-Fi)"
                : string.Format("发现 {0} 个可下载文件 (共 {1})", _remoteItems.Count, Protocol.FormatSize(totalSize));
        }

        private async void StartDownloadSelectedOrAll(bool all)
        {
            if (_isDownloading) return;

            List<RemoteFileItem> queue = new List<RemoteFileItem>();
            if (all)
            {
                queue.AddRange(_remoteItems);
            }
            else
            {
                foreach (ListViewItem lvi in _lvRemote.SelectedItems)
                {
                    RemoteFileItem item = lvi.Tag as RemoteFileItem;
                    if (item != null) queue.Add(item);
                }
            }

            if (queue.Count == 0)
            {
                MessageBox.Show(this, "请先选择要下载的文件。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _isDownloading = true;
            _btnDownloadSelected.Enabled = false;
            _btnDownloadAll.Enabled = false;
            _btnCancelDownload.Visible = true;
            _downloadCts = new CancellationTokenSource();
            CancellationToken ct = _downloadCts.Token;

            try
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    RemoteFileItem item = queue[i];
                    int index = i + 1;
                    int totalCount = queue.Count;

                    string savedPath = await MultiDownloader.DownloadFileAsync(
                        item,
                        _downloadDir,
                        delegate(long done, long total, double speed)
                        {
                            if (IsDisposed) return;
                            try
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    if (IsDisposed) return;
                                    int pct = total > 0 ? (int)Math.Min(1000, (done * 1000L) / total) : 1000;
                                    _progressBar.Value = pct;
                                    _lblSpeed.Text = string.Format(
                                        "[{0}/{1}] {2} — {3} / {4} ({5})",
                                        index,
                                        totalCount,
                                        item.Name,
                                        Protocol.FormatSize(done),
                                        Protocol.FormatSize(total),
                                        Protocol.FormatSpeed(speed));
                                }));
                            }
                            catch { }
                        },
                        ct);
                }

                _progressBar.Value = 1000;
                _lblSpeed.Text = string.Format("下载完成！已保存至: {0}", _downloadDir);
            }
            catch (OperationCanceledException)
            {
                _progressBar.Value = 0;
                _lblSpeed.Text = "下载已取消";
            }
            catch (Exception ex)
            {
                _progressBar.Value = 0;
                _lblSpeed.Text = "下载失败: " + ex.Message;
            }
            finally
            {
                _isDownloading = false;
                _btnDownloadSelected.Enabled = true;
                _btnDownloadAll.Enabled = true;
                _btnCancelDownload.Visible = false;
                if (_downloadCts != null)
                {
                    _downloadCts.Dispose();
                    _downloadCts = null;
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_downloadCts != null) _downloadCts.Cancel();
            _discovery.Dispose();
            _server.Dispose();
            base.OnFormClosing(e);
        }
    }
}
