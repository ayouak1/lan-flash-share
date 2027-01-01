# 局域网极速快传 (LanFlashShare)

极简、完全匿名的局域网一对多文件与聊天广播工具，支持 **Windows**、**Android** 与 **iOS** 原生客户端跨平台高速互通。

## 核心特性
- **非点对点 / 完全匿名**：无需登录、无需配对码、无需设备名。任意设备添加分享文件或发送消息后，局域网内其余打开本软件的设备自动发现并直接预览、复制或下载。
- **图片与日常分享顺滑体验**：
  - **Android 原生相册连选 & 一键粘贴**：独立 `+ 相册`（Android 原生半屏多选网格，单击连选照片与视频、零存储权限弹窗）、`+ 文件` 与 `粘贴`（一键广播剪贴板截图或文字），远端图片自动展示圆角缩略图；接收的图片与视频直存系统相册（`Pictures/LanShare`、`Movies/LanShare`）并支持列表内一键「打开」。
  - **跨端格式无感互通**：iOS 相册选图保留干净原文件名并自动将 `.HEIC/.HEIF` 高质量转为 `.JPG`；Windows 支持拖放、`Ctrl+V` 粘贴截图广播，并支持含 `.WEBP` 在内的任意远端图片一键复制到系统剪贴板。
  - **无阻塞动态下载排队**：三端在下载途中继续点击其他文件自动追加至队尾，不再阻塞拒绝。
- **极速传输**：
  - UDP `45678` 局域网全网段广播自动发现 + 主动探测秒级刷新。
  - 明文局域网 HTTP/1.1 + `Range (206 Partial Content)` 传输，无加密/握手开销。
  - 大文件（>= 2 MB）自动开启 **6 线程并发分段下载** + `1 MB` 流式缓冲 + `2 MB` Socket 缓冲区，跑满 Wi-Fi 6 / 千兆局域网带宽。

## 目录结构
- `windows/`：Windows 原生 C# WinForms 客户端（已编译 `windows/dist/LanShare.exe`）
  - `windows/build.bat`：使用系统自带 `.NET Framework 4.x csc.exe` 编译
  - `windows/install.bat`：安装到 `%LOCALAPPDATA%\LanShare` 并创建桌面/开始菜单快捷方式及防火墙放行规则
  - `windows/uninstall.bat`：卸载
  - `windows/tests/ProtocolTests.cs`：协议、并发下载、SHA-256 完整性、边界条件与 UDP 发现自动化测试
- `android/`：Android 原生 Kotlin Gradle 工程（`minSdk 26`, `targetSdk 35`）
  - 使用 Android Studio 打开 `android/` 目录即可直接构建安装 APK（本机未安装 JDK/Gradle，未在本地生成 APK）。
