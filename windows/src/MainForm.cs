using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LanFlashShare
{
    public class MainForm : Form
    {
        private readonly HttpFileServer _server;
        private readonly UdpDiscovery _discovery;
        private string _downloadDir;
        private readonly string _configDir;

        private ListView _lvShare;
        private ListView _lvRemote;
        private Label _lblShareStatus;
        private Label _lblRemoteStatus;
        private Label _lblSpeed;
        private ProgressBar _progressBar;
        private Button _btnDownloadSelected;
        private Button _btnDownloadAll;
        private Button _btnCancelDownload;

        private RichTextBox _rtbChat;
        private TextBox _txtChatInput;
        private TextBox _txtNickname;
        private Label _lblChatStatus;
        private Label _lblOnlinePeers;
        private Button _btnSendChat;

        private struct ChatBodySpan
        {
            public int TotalStart;
            public int TotalEnd;
            public int BodyStart;
            public int BodyLength;
        }

        private List<RemoteFileItem> _remoteItems = new List<RemoteFileItem>();
        private readonly List<ChatBodySpan> _chatBodySpans = new List<ChatBodySpan>();
        private CancellationTokenSource _downloadCts;
        private bool _isDownloading;

        public MainForm()
        {
            _configDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LanShare");
            _downloadDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "LanShare");
            try
            {
                string cfgPath = Path.Combine(_configDir, "download_dir.txt");
                if (File.Exists(cfgPath))
                {
                    string saved = File.ReadAllText(cfgPath).Trim();
                    if (!string.IsNullOrEmpty(saved)) _downloadDir = saved;
                }
            }
            catch { }

            _server = new HttpFileServer();
            _discovery = new UdpDiscovery(_server, true);
            _discovery.RemoteFilesUpdated += OnRemoteFilesUpdated;
            _discovery.PeerCountUpdated += OnPeerCountUpdated;
            _server.Chat.MessagesChanged += OnChatMessagesChanged;

            InitializeUi();

            _server.Start(Protocol.DefaultHttpPort);
            _discovery.Start();
            _lblShareStatus.Text = string.Format("未分享文件 · 服务端口: {0}", _server.Port);
        }

        private void InitializeUi()
        {
            Text = "局域网极速快传 · 完全匿名";
            Size = new Size(1120, 680);
            MinimumSize = new Size(880, 540);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(241, 245, 249);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(14);
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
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

            // --- Main Split: Left (Files) / Right (LAN Chat) ---
            SplitContainer split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 8,
                SplitterDistance = 640,
                BackColor = Color.FromArgb(241, 245, 249)
            };
            root.Controls.Add(split, 0, 1);

            TableLayoutPanel leftLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 44f));
            leftLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 56f));
            split.Panel1.Controls.Add(leftLayout);

            // --- Top-Left: Local Share Panel ---
            Panel sharePanel = CreateCardPanel();
            leftLayout.Controls.Add(sharePanel, 0, 0);

            Panel shareHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(4, 4, 4, 4) };
            sharePanel.Controls.Add(shareHeader);

            Label lblShareTitle = new Label
            {
                Text = "本机分享（拖拽文件/文件夹到此处）",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(4, 9)
            };
            shareHeader.Controls.Add(lblShareTitle);

            Button btnClear = CreateFlatButton("清空", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnClear.Dock = DockStyle.Right;
            btnClear.Width = 60;
            btnClear.Click += delegate
            {
                _server.ClearFiles();
                RefreshShareList();
                _discovery.BroadcastNow();
            };

            Button btnAddFolder = CreateFlatButton("+ 文件夹", Color.FromArgb(37, 99, 235), Color.White);
            btnAddFolder.Dock = DockStyle.Right;
            btnAddFolder.Width = 82;
            btnAddFolder.Click += OnAddFolderClick;

            Button btnAddFiles = CreateFlatButton("+ 文件", Color.FromArgb(16, 185, 129), Color.White);
            btnAddFiles.Dock = DockStyle.Right;
            btnAddFiles.Width = 76;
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
            _lvShare.Columns.Add("文件名", 220);
            _lvShare.Columns.Add("大小", 90);
            _lvShare.Columns.Add("本地路径", 260);
            _lvShare.DragEnter += OnShareDragEnter;
            _lvShare.DragDrop += OnShareDragDrop;
            _lvShare.KeyDown += OnShareKeyDown;
            sharePanel.Controls.Add(_lvShare);
            _lvShare.BringToFront();

            // --- Bottom-Left: Remote LAN Files Panel ---
            Panel remotePanel = CreateCardPanel();
            leftLayout.Controls.Add(remotePanel, 0, 1);

            Panel remoteHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(4, 4, 4, 4) };
            remotePanel.Controls.Add(remoteHeader);

            Label lblRemoteTitle = new Label
            {
                Text = "局域网可下载文件（双击下载）",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(4, 9)
            };
            remoteHeader.Controls.Add(lblRemoteTitle);

            Button btnOpenDir = CreateFlatButton("目录", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnOpenDir.Dock = DockStyle.Right;
            btnOpenDir.Width = 50;
            btnOpenDir.Click += delegate
            {
                if (!Directory.Exists(_downloadDir)) Directory.CreateDirectory(_downloadDir);
                Process.Start("explorer.exe", "\"" + _downloadDir + "\"");
            };

            Button btnChangeDir = CreateFlatButton("更改目录", Color.FromArgb(239, 246, 255), Color.FromArgb(37, 99, 235));
            btnChangeDir.Dock = DockStyle.Right;
            btnChangeDir.Width = 74;
            btnChangeDir.Click += delegate
            {
                using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择文件下载保存目录";
                    dlg.SelectedPath = _downloadDir;
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                    {
                        _downloadDir = dlg.SelectedPath;
                        try
                        {
                            if (!Directory.Exists(_configDir)) Directory.CreateDirectory(_configDir);
                            File.WriteAllText(Path.Combine(_configDir, "download_dir.txt"), _downloadDir);
                        }
                        catch { }
                        if (!_isDownloading)
                        {
                            _lblSpeed.Text = string.Format("就绪 · 保存目录: {0}", _downloadDir);
                        }
                    }
                }
            };

            _btnDownloadAll = CreateFlatButton("全部下载", Color.FromArgb(37, 99, 235), Color.White);
            _btnDownloadAll.Dock = DockStyle.Right;
            _btnDownloadAll.Width = 76;
            _btnDownloadAll.Click += delegate { StartDownloadSelectedOrAll(true); };

            _btnDownloadSelected = CreateFlatButton("下载选中", Color.FromArgb(16, 185, 129), Color.White);
            _btnDownloadSelected.Dock = DockStyle.Right;
            _btnDownloadSelected.Width = 76;
            _btnDownloadSelected.Click += delegate { StartDownloadSelectedOrAll(false); };

            Button btnPreview = CreateFlatButton("预览", Color.FromArgb(243, 232, 255), Color.FromArgb(126, 34, 206));
            btnPreview.Dock = DockStyle.Right;
            btnPreview.Width = 52;
            btnPreview.Click += delegate { PreviewSelectedImage(); };

            Button btnRefresh = CreateFlatButton("刷新", Color.FromArgb(226, 232, 240), Color.FromArgb(51, 65, 85));
            btnRefresh.Dock = DockStyle.Right;
            btnRefresh.Width = 50;
            btnRefresh.Click += delegate { _discovery.SendDiscoverProbe(); };

            remoteHeader.Controls.Add(btnChangeDir);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 4 });
            remoteHeader.Controls.Add(btnOpenDir);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(_btnDownloadAll);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(_btnDownloadSelected);
            remoteHeader.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6 });
            remoteHeader.Controls.Add(btnPreview);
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
            _lvRemote.Columns.Add("文件名", 420);
            _lvRemote.Columns.Add("大小", 110);
            _lvRemote.DoubleClick += delegate
            {
                RemoteFileItem sel = GetFirstSelectedRemoteItem();
                if (sel != null && Protocol.IsImageFile(sel.Name))
                {
                    ShowImagePreviewDialog(sel);
                }
                else
                {
                    StartDownloadSelectedOrAll(false);
                }
            };
            ContextMenuStrip remoteMenu = new ContextMenuStrip();
            ToolStripMenuItem itemPreview = new ToolStripMenuItem("预览图片", null, delegate { PreviewSelectedImage(); });
            ToolStripMenuItem itemCopyImg = new ToolStripMenuItem("复制图片", null, delegate { CopySelectedImage(); });
            ToolStripMenuItem itemDownload = new ToolStripMenuItem("下载选中", null, delegate { StartDownloadSelectedOrAll(false); });
            remoteMenu.Items.Add(itemPreview);
            remoteMenu.Items.Add(itemCopyImg);
            remoteMenu.Items.Add(itemDownload);
            remoteMenu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                RemoteFileItem sel = GetFirstSelectedRemoteItem();
                if (sel == null)
                {
                    e.Cancel = true;
                    return;
                }
                bool isImg = Protocol.IsImageFile(sel.Name);
                itemPreview.Visible = isImg;
                itemCopyImg.Visible = isImg;
            };
            _lvRemote.ContextMenuStrip = remoteMenu;
            remotePanel.Controls.Add(_lvRemote);
            _lvRemote.BringToFront();

            // --- Right: LAN Chat Panel ---
            Panel chatPanel = CreateCardPanel();
            split.Panel2.Controls.Add(chatPanel);

            Panel chatHeader = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(4, 4, 4, 4) };
            chatPanel.Controls.Add(chatHeader);

            Label lblChatTitle = new Label
            {
                Text = "局域网聊天",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59),
                Location = new Point(4, 9)
            };
            chatHeader.Controls.Add(lblChatTitle);

            _lblOnlinePeers = new Label
            {
                Text = "在线节点: 0",
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(5, 150, 105),
                BackColor = Color.FromArgb(236, 253, 245),
                Padding = new Padding(6, 4, 6, 4),
                Dock = DockStyle.Right
            };
            chatHeader.Controls.Add(_lblOnlinePeers);

            Panel nickBar = new Panel { Dock = DockStyle.Top, Height = 32, Padding = new Padding(4, 2, 4, 4) };
            chatPanel.Controls.Add(nickBar);

            Label lblNick = new Label
            {
                Text = "昵称:",
                AutoSize = true,
                ForeColor = Color.FromArgb(71, 85, 105),
                Location = new Point(4, 6)
            };
            nickBar.Controls.Add(lblNick);

            string defaultNick = "匿名-" + (_discovery.NodeId.Length >= 4 ? _discovery.NodeId.Substring(0, 4) : _discovery.NodeId);
            _txtNickname = new TextBox
            {
                Text = defaultNick,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(48, 3),
                Width = Math.Max(140, nickBar.ClientSize.Width - 54),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            nickBar.Controls.Add(_txtNickname);

            TableLayoutPanel chatInputBar = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 38,
                Padding = new Padding(0, 6, 0, 0),
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0)
            };
            chatInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            chatInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76f));
            chatInputBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            chatPanel.Controls.Add(chatInputBar);

            BorderPanel chatInputBox = new BorderPanel(Color.FromArgb(203, 213, 225))
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                Padding = new Padding(6, 5, 6, 3),
                Margin = new Padding(0, 0, 6, 0)
            };
            chatInputBar.Controls.Add(chatInputBox, 0, 0);

            _txtChatInput = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White
            };
            _txtChatInput.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    SendChatFromUi();
                }
            };
            chatInputBox.Controls.Add(_txtChatInput);

            _btnSendChat = CreateFlatButton("发送", Color.FromArgb(37, 99, 235), Color.White);
            _btnSendChat.Dock = DockStyle.Fill;
            _btnSendChat.Margin = new Padding(0);
            _btnSendChat.Click += delegate { SendChatFromUi(); };
            chatInputBar.Controls.Add(_btnSendChat, 1, 0);

            _lblChatStatus = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 20,
                AutoEllipsis = true,
                Text = "共 0 条 · 在线节点自动同步记录",
                Font = new Font("Microsoft YaHei UI", 8f),
                ForeColor = Color.FromArgb(100, 116, 139),
                TextAlign = ContentAlignment.MiddleLeft
            };
            chatPanel.Controls.Add(_lblChatStatus);

            _rtbChat = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(248, 250, 252),
                Font = new Font("Microsoft YaHei UI", 9.5f),
                WordWrap = true,
                DetectUrls = true
            };
            int lastRightClickChar = -1;
            _rtbChat.MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right)
                {
                    if (_rtbChat.TextLength == 0)
                    {
                        lastRightClickChar = -1;
                        return;
                    }
                    Point pt = e.Location;
                    int lastIdx = Math.Max(0, _rtbChat.TextLength - 1);
                    Point lastPos = _rtbChat.GetPositionFromCharIndex(lastIdx);
                    int lineHeight = (int)Math.Ceiling(_rtbChat.Font.GetHeight()) + 4;
                    if (pt.Y > lastPos.Y + lineHeight)
                    {
                        lastRightClickChar = -1;
                    }
                    else
                    {
                        int ch = _rtbChat.GetCharIndexFromPosition(pt);
                        int lineIdx = _rtbChat.GetLineFromCharIndex(ch);
                        if (lineIdx >= 0 && lineIdx < _rtbChat.Lines.Length && !string.IsNullOrEmpty(_rtbChat.Lines[lineIdx]))
                        {
                            lastRightClickChar = ch;
                        }
                        else
                        {
                            lastRightClickChar = -1;
                        }
                    }
                }
            };
            _rtbChat.LinkClicked += delegate(object sender, LinkClickedEventArgs e)
            {
                try { Process.Start(e.LinkText); } catch { }
            };

            ContextMenuStrip chatMenu = new ContextMenuStrip();
            ToolStripMenuItem itemCopySel = new ToolStripMenuItem("复制选中文本", null, delegate
            {
                BeginInvoke(new Action(delegate
                {
                    CopyFromRichTextBox(copyAll: false, fallbackCharIndex: -1);
                }));
            });
            ToolStripMenuItem itemCopyLine = new ToolStripMenuItem("复制消息内容", null, delegate
            {
                int targetChar = lastRightClickChar;
                BeginInvoke(new Action(delegate
                {
                    CopyFromRichTextBox(copyAll: false, fallbackCharIndex: targetChar);
                }));
            });
            ToolStripMenuItem itemCopyAll = new ToolStripMenuItem("复制全部聊天记录", null, delegate
            {
                BeginInvoke(new Action(delegate
                {
                    CopyFromRichTextBox(copyAll: true, fallbackCharIndex: -1);
                }));
            });
            chatMenu.Items.Add(itemCopySel);
            chatMenu.Items.Add(itemCopyLine);
            chatMenu.Items.Add(itemCopyAll);
            chatMenu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (_rtbChat.TextLength == 0)
                {
                    e.Cancel = true;
                    return;
                }
                bool hasSel = _rtbChat.SelectionLength > 0;
                itemCopySel.Visible = hasSel;
                itemCopyLine.Visible = !hasSel && lastRightClickChar >= 0;
                itemCopyAll.Visible = true;
            };
            _rtbChat.ContextMenuStrip = chatMenu;
            chatPanel.Controls.Add(_rtbChat);
            _rtbChat.BringToFront();

            // --- Bottom: Speed & Progress Bar ---
            Panel bottomPanel = CreateCardPanel();
            bottomPanel.Padding = new Padding(10, 8, 10, 8);
            root.Controls.Add(bottomPanel, 0, 2);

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

        private void CopyFromRichTextBox(bool copyAll, int fallbackCharIndex)
        {
            if (IsDisposed || _rtbChat == null || _rtbChat.TextLength == 0) return;

            int oldStart = _rtbChat.SelectionStart;
            int oldLen = _rtbChat.SelectionLength;
            try
            {
                if (copyAll)
                {
                    _rtbChat.SelectAll();
                }
                else if (_rtbChat.SelectionLength == 0 && fallbackCharIndex >= 0)
                {
                    bool matched = false;
                    for (int i = 0; i < _chatBodySpans.Count; i++)
                    {
                        ChatBodySpan span = _chatBodySpans[i];
                        if (fallbackCharIndex >= span.TotalStart && fallbackCharIndex <= span.TotalEnd && span.BodyLength > 0)
                        {
                            _rtbChat.Select(span.BodyStart, span.BodyLength);
                            matched = true;
                            break;
                        }
                    }
                    if (!matched && _rtbChat.Lines.Length > 0)
                    {
                        int lineIdx = _rtbChat.GetLineFromCharIndex(fallbackCharIndex);
                        if (lineIdx >= 0 && lineIdx < _rtbChat.Lines.Length)
                        {
                            int lineStart = _rtbChat.GetFirstCharIndexFromLine(lineIdx);
                            int lineLen = _rtbChat.Lines[lineIdx].Length;
                            if (lineStart >= 0 && lineLen > 0)
                            {
                                _rtbChat.Select(lineStart, lineLen);
                            }
                        }
                    }
                }

                if (_rtbChat.SelectionLength > 0)
                {
                    int copiedLen = _rtbChat.SelectionLength;
                    _rtbChat.Copy();
                    _lblChatStatus.Text = string.Format("已复制 {0} 个字符到剪贴板", copiedLen);
                }
            }
            catch (Exception ex)
            {
                _lblChatStatus.Text = "复制失败: " + ex.Message;
            }
            finally
            {
                if (copyAll || oldLen == 0)
                {
                    _rtbChat.Select(oldStart, oldLen);
                }
            }
        }

        private sealed class BorderPanel : Panel
        {
            private readonly Color _borderColor;

            public BorderPanel(Color borderColor)
            {
                _borderColor = borderColor;
                SetStyle(
                    ControlStyles.ResizeRedraw |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint,
                    true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                using (Pen pen = new Pen(_borderColor, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private static Panel CreateCardPanel()
        {
            BorderPanel p = new BorderPanel(Color.FromArgb(226, 232, 240));
            p.Dock = DockStyle.Fill;
            p.BackColor = Color.White;
            p.Padding = new Padding(12);
            p.Margin = new Padding(0, 0, 0, 8);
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
                _discovery.BroadcastNow();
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

        private async void SendChatFromUi()
        {
            string text = _txtChatInput.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            _txtChatInput.Clear();
            string nick = _txtNickname.Text;
            try
            {
                await _discovery.SendChatMessageAsync(nick, text);
            }
            catch
            {
                // Ignore transient send error; anti-entropy syncs if needed
            }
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
            _lblOnlinePeers.Text = string.Format("在线节点: {0}", count);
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

            List<ChatMessage> list = messages ?? new List<ChatMessage>();
            _rtbChat.Clear();
            _chatBodySpans.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                ChatMessage m = list[i];
                bool isSelf = m.SenderId == _discovery.NodeId;
                DateTime localTime = DateTimeOffset.FromUnixTimeMilliseconds(m.Ts).LocalDateTime;
                string timeStr = localTime.ToString("HH:mm:ss");

                int totalStart = _rtbChat.TextLength;
                _rtbChat.SelectionStart = _rtbChat.TextLength;
                _rtbChat.SelectionLength = 0;
                _rtbChat.SelectionColor = isSelf ? Color.FromArgb(5, 150, 105) : Color.FromArgb(37, 99, 235);
                _rtbChat.SelectionFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
                _rtbChat.AppendText(string.Format("[{0}] {1}", timeStr, m.SenderName ?? "匿名"));
                if (isSelf) _rtbChat.AppendText(" (我)");

                _rtbChat.SelectionColor = Color.FromArgb(30, 41, 59);
                _rtbChat.SelectionFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
                _rtbChat.AppendText(": ");
                int bodyStart = _rtbChat.TextLength;
                string bodyText = m.Text ?? string.Empty;
                _rtbChat.AppendText(bodyText);
                int bodyLength = _rtbChat.TextLength - bodyStart;
                _rtbChat.AppendText(Environment.NewLine);
                int totalEnd = Math.Max(totalStart, _rtbChat.TextLength - 1);

                _chatBodySpans.Add(new ChatBodySpan
                {
                    TotalStart = totalStart,
                    TotalEnd = totalEnd,
                    BodyStart = bodyStart,
                    BodyLength = bodyLength
                });
            }
            _rtbChat.SelectionStart = _rtbChat.TextLength;
            _rtbChat.ScrollToCaret();

            _lblChatStatus.Text = string.Format("共 {0} 条 · 在线节点自动同步记录", list.Count);
        }

        private RemoteFileItem GetFirstSelectedRemoteItem()
        {
            if (_lvRemote.SelectedItems.Count == 0) return null;
            return _lvRemote.SelectedItems[0].Tag as RemoteFileItem;
        }

        private void PreviewSelectedImage()
        {
            RemoteFileItem sel = GetFirstSelectedRemoteItem();
            if (sel == null)
            {
                MessageBox.Show(this, "请先在列表中选中一张图片。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!Protocol.IsImageFile(sel.Name))
            {
                MessageBox.Show(this, "该文件不是常见图片格式（支持 jpg/png/gif/bmp）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ShowImagePreviewDialog(sel);
        }

        private async void CopySelectedImage()
        {
            RemoteFileItem sel = GetFirstSelectedRemoteItem();
            if (sel == null || !Protocol.IsImageFile(sel.Name)) return;
            _lblSpeed.Text = "正在加载图片到剪贴板: " + sel.Name;
            try
            {
                using (Image img = await FetchRemoteImageAsync(sel))
                {
                    Clipboard.SetDataObject(new Bitmap(img), true, 10, 50);
                    _lblSpeed.Text = "已复制图片到剪贴板: " + sel.Name;
                }
            }
            catch (Exception ex)
            {
                _lblSpeed.Text = "复制图片失败: " + ex.Message;
            }
        }

        private static Task<Image> FetchRemoteImageAsync(RemoteFileItem item)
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
                    byte[] bytes = ms.ToArray();
                    using (MemoryStream imgStream = new MemoryStream(bytes))
                    using (Image raw = Image.FromStream(imgStream))
                    {
                        return (Image)new Bitmap(raw);
                    }
                }
            });
        }

        private async void ShowImagePreviewDialog(RemoteFileItem item)
        {
            Form dlg = new Form();
            dlg.Text = "图片预览 - " + item.Name;
            dlg.Size = new Size(820, 620);
            dlg.MinimumSize = new Size(480, 360);
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.BackColor = Color.FromArgb(241, 245, 249);
            if (Icon != null) dlg.Icon = Icon;

            Panel topBar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Color.White, Padding = new Padding(12, 8, 12, 8) };
            Label lblInfo = new Label
            {
                Text = string.Format("正在加载 {0} ({1})...", item.Name, Protocol.FormatSize(item.Size)),
                AutoSize = true,
                Dock = DockStyle.Left,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Button btnCopy = CreateFlatButton("复制图片", Color.FromArgb(37, 99, 235), Color.White);
            btnCopy.Dock = DockStyle.Right;
            btnCopy.Width = 96;
            btnCopy.Enabled = false;

            Button btnDl = CreateFlatButton("下载保存", Color.FromArgb(16, 185, 129), Color.White);
            btnDl.Dock = DockStyle.Right;
            btnDl.Width = 96;
            btnDl.Click += delegate
            {
                StartDownloadSelectedOrAll(false);
                dlg.Close();
            };

            topBar.Controls.Add(lblInfo);
            topBar.Controls.Add(btnCopy);
            topBar.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
            topBar.Controls.Add(btnDl);

            PictureBox pb = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.FromArgb(15, 23, 42)
            };

            dlg.Controls.Add(pb);
            dlg.Controls.Add(topBar);

            Image loadedImg = null;
            btnCopy.Click += delegate
            {
                if (loadedImg == null) return;
                try
                {
                    Clipboard.SetDataObject(new Bitmap(loadedImg), true, 10, 50);
                    lblInfo.Text = string.Format("已复制到剪贴板！({0}×{1}, {2})", loadedImg.Width, loadedImg.Height, Protocol.FormatSize(item.Size));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dlg, "复制失败: " + ex.Message, "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            dlg.FormClosed += delegate
            {
                if (loadedImg != null)
                {
                    pb.Image = null;
                    loadedImg.Dispose();
                    loadedImg = null;
                }
            };

            dlg.Show(this);

            try
            {
                loadedImg = await FetchRemoteImageAsync(item);
                if (dlg.IsDisposed)
                {
                    loadedImg.Dispose();
                    loadedImg = null;
                    return;
                }
                pb.Image = loadedImg;
                btnCopy.Enabled = true;
                lblInfo.Text = string.Format("{0} ({1}×{2}, {3})", item.Name, loadedImg.Width, loadedImg.Height, Protocol.FormatSize(item.Size));
            }
            catch (Exception ex)
            {
                if (!dlg.IsDisposed)
                {
                    lblInfo.Text = "加载失败: " + ex.Message;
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
