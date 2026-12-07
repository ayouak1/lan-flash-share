# 局域网极速快传 (LanFlashShare)

极简、完全匿名的局域网一对多文件分享工具，支持 **Windows** 与 **Android** 原生安装与跨平台高速互通。

## 核心特性
- **非点对点 / 完全匿名**：无需登录、无需配对码、无需设备名。任意设备添加分享文件后，局域网内其余打开本软件的设备自动发现并直接下载。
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
