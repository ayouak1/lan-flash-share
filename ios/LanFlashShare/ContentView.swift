import SwiftUI
import UIKit
import PhotosUI
import UniformTypeIdentifiers

final class ShareViewModel: ObservableObject {
    @Published var sharedFiles: [SharedFileEntry] = []
    @Published var remoteFiles: [RemoteFileItem] = []
    @Published var chatMessages: [ChatMessage] = []
    @Published var onlinePeerCount: Int = 0
    @Published var serverPort: Int = Int(Protocol.defaultHttpPort)
    @Published var downloadDirName: String = MultiDownloader.currentDownloadFolderName()
    @Published var statusText: String = "就绪 · 保存至 \(MultiDownloader.currentDownloadFolderName())"
    @Published var progressValue: Double = 0
    @Published var isDownloading: Bool = false

    private let server = HttpFileServer()
    private lazy var discovery = UdpDiscovery(
        server: server,
        onRemoteFilesUpdated: { [weak self] items in
            self?.remoteFiles = items
        },
        onPeerCountUpdated: { [weak self] count in
            self?.onlinePeerCount = count
        }
    )
    private var downloadToken: DownloadCancellationToken?
    private let queueLock = NSLock()
    private var pendingQueue: [RemoteFileItem] = []
    private var queuedIds = Set<String>()
    private var queueTotalCount: Int = 0
    private var queueCompletedCount: Int = 0
    private let lifecycleQueue = DispatchQueue(label: "com.lanflash.lifecycle", qos: .userInitiated)
    private let lifecycleLock = NSLock()
    private var isForeground: Bool = true
    private var bgTaskId: UIBackgroundTaskIdentifier = .invalid

    var nodeId: String { discovery.nodeId }

    init() {
        server.chat.onChanged = { [weak self] msgs in
            DispatchQueue.main.async {
                self?.chatMessages = msgs
            }
        }
        server.onPortChanged = { [weak self] newPort in
            DispatchQueue.main.async {
                self?.serverPort = newPort
            }
            self?.discovery.broadcastNow()
        }
        server.start(preferredPort: Int(Protocol.defaultHttpPort))
        serverPort = server.port
        discovery.start()
    }

    func handleDidEnterBackground() {
        lifecycleLock.lock()
        isForeground = false
        lifecycleLock.unlock()

        if isDownloading {
            cancelDownload()
        }
        let app = UIApplication.shared
        if bgTaskId != .invalid {
            app.endBackgroundTask(bgTaskId)
            bgTaskId = .invalid
        }
        var taskId: UIBackgroundTaskIdentifier = .invalid
        taskId = app.beginBackgroundTask(withName: "LanFlashSuspend") { [weak self] in
            if taskId != .invalid {
                app.endBackgroundTask(taskId)
            }
            self?.bgTaskId = .invalid
        }
        bgTaskId = taskId

        lifecycleQueue.async { [weak self] in
            guard let self = self else {
                if taskId != .invalid { app.endBackgroundTask(taskId) }
                return
            }
            self.lifecycleLock.lock()
            let shouldSuspend = !self.isForeground
            self.lifecycleLock.unlock()

            if shouldSuspend {
                self.discovery.suspendForBackground()
                self.server.suspendListening()
            }
            DispatchQueue.main.async {
                if taskId != .invalid {
                    app.endBackgroundTask(taskId)
                }
                if self.bgTaskId == taskId {
                    self.bgTaskId = .invalid
                }
            }
        }
    }

    func handleWillEnterForeground() {
        lifecycleLock.lock()
        isForeground = true
        lifecycleLock.unlock()

        if bgTaskId != .invalid {
            UIApplication.shared.endBackgroundTask(bgTaskId)
            bgTaskId = .invalid
        }

        lifecycleQueue.async { [weak self] in
            guard let self = self else { return }
            self.lifecycleLock.lock()
            let shouldResume = self.isForeground
            self.lifecycleLock.unlock()
            guard shouldResume else { return }

            self.server.resumeListening()
            let latestPort = self.server.port
            DispatchQueue.main.async {
                self.serverPort = latestPort
            }
            self.discovery.resumeFromBackground()
        }
    }

    deinit {
        downloadToken?.cancel()
        discovery.stop()
        server.stop()
    }

    func addFiles(urls: [URL]) {
        server.addFiles(urls: urls)
        sharedFiles = server.getSnapshot()
        discovery.broadcastNow()
    }

    func removeShared(fid: String) {
        server.removeFile(fid: fid)
        sharedFiles = server.getSnapshot()
        discovery.broadcastNow()
    }

    func clearShared() {
        server.clearFiles()
        sharedFiles = []
        discovery.broadcastNow()
    }

    func sendChat(senderName: String, text: String) {
        discovery.sendChatMessage(senderName: senderName, text: text)
    }

    func setCustomDownloadDir(_ url: URL) {
        MultiDownloader.saveCustomDownloadDirectory(url)
        downloadDirName = MultiDownloader.currentDownloadFolderName()
        statusText = "就绪 · 保存至 \(downloadDirName)"
    }

    func refreshRemote() {
        discovery.sendDiscoverProbe()
    }

    func importFromShareExtension(url: URL?, senderName: String) -> Int {
        var switchedTab = -1
        let appGroupId = "group.com.lanflash.share"

        if let groupDir = FileManager.default
            .containerURL(forSecurityApplicationGroupIdentifier: appGroupId)?
            .appendingPathComponent("IncomingShare", isDirectory: true),
           let entries = try? FileManager.default.contentsOfDirectory(at: groupDir, includingPropertiesForKeys: nil) {
            let files = entries.filter { !$0.lastPathComponent.hasPrefix(".") }
            if !files.isEmpty {
                let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first!
                    .appendingPathComponent("SharedIncoming", isDirectory: true)
                try? FileManager.default.createDirectory(at: docs, withIntermediateDirectories: true)
                var copied: [URL] = []
                for src in files {
                    var dst = docs.appendingPathComponent(src.lastPathComponent)
                    if FileManager.default.fileExists(atPath: dst.path) {
                        dst = docs.appendingPathComponent("\(Int(Date().timeIntervalSince1970))_\(src.lastPathComponent)")
                    }
                    if (try? FileManager.default.moveItem(at: src, to: dst)) != nil {
                        copied.append(dst)
                    } else if (try? FileManager.default.copyItem(at: src, to: dst)) != nil {
                        try? FileManager.default.removeItem(at: src)
                        copied.append(dst)
                    }
                }
                if !copied.isEmpty {
                    addFiles(urls: copied)
                    statusText = "已从系统分享加入 \(copied.count) 个文件并广播"
                    switchedTab = 0
                }
            }
        }

        var sharedText: String? = nil
        if let ud = UserDefaults(suiteName: appGroupId),
           let t = ud.string(forKey: "PendingShareText"), !t.isEmpty {
            sharedText = t
            ud.removeObject(forKey: "PendingShareText")
            ud.synchronize()
        } else if let url = url,
                  let comps = URLComponents(url: url, resolvingAgainstBaseURL: false),
                  let t = comps.queryItems?.first(where: { $0.name == "text" })?.value, !t.isEmpty {
            sharedText = t
        }
        if let txt = sharedText {
            sendChat(senderName: senderName, text: txt)
            if switchedTab < 0 { switchedTab = 1 }
        }
        return switchedTab
    }

    func cancelDownload() {
        queueLock.lock()
        pendingQueue.removeAll()
        queuedIds.removeAll()
        queueLock.unlock()
        downloadToken?.cancel()
    }

    func startDownload(queue: [RemoteFileItem]) {
        guard !queue.isEmpty else { return }

        queueLock.lock()
        if !isDownloading {
            pendingQueue.removeAll()
            queuedIds.removeAll()
            queueCompletedCount = 0
            queueTotalCount = 0
        }
        var added = 0
        for item in queue {
            if queuedIds.contains(item.id) { continue }
            pendingQueue.append(item)
            queuedIds.insert(item.id)
            queueTotalCount += 1
            added += 1
        }
        let alreadyRunning = isDownloading
        let curDone = queueCompletedCount
        let curTotal = queueTotalCount
        if !alreadyRunning && added > 0 {
            isDownloading = true
        }
        queueLock.unlock()

        if added == 0 {
            statusText = "所选文件已在下载队列中"
            return
        }
        if alreadyRunning {
            statusText = "已追加 \(added) 个文件到队列 (\(curDone + 1)/\(curTotal))"
            return
        }

        let token = DownloadCancellationToken()
        downloadToken = token
        progressValue = 0

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            do {
                while true {
                    self.queueLock.lock()
                    guard !self.pendingQueue.isEmpty else {
                        self.queueLock.unlock()
                        break
                    }
                    let item = self.pendingQueue.removeFirst()
                    let currentIndex = self.queueCompletedCount + 1
                    self.queueLock.unlock()

                    let saved = try MultiDownloader.downloadFile(item: item, token: token) { done, total, speed in
                        let pct = total > 0 ? min(1.0, Double(done) / Double(total)) : 1.0
                        self.queueLock.lock()
                        let latestTotal = self.queueTotalCount
                        self.queueLock.unlock()
                        DispatchQueue.main.async {
                            self.progressValue = pct
                            self.statusText = "[\(currentIndex)/\(latestTotal)] \(item.name) — \(Protocol.formatSize(done)) / \(Protocol.formatSize(total)) (\(Protocol.formatSpeed(speed)))"
                        }
                    }

                    self.queueLock.lock()
                    self.queuedIds.remove(item.id)
                    self.queueCompletedCount += 1
                    self.queueLock.unlock()

                    DispatchQueue.main.async {
                        self.statusText = "完成: \(saved.lastPathComponent)"
                    }
                }
                self.queueLock.lock()
                let doneTotal = self.queueCompletedCount
                self.pendingQueue.removeAll()
                self.queuedIds.removeAll()
                self.queueLock.unlock()

                DispatchQueue.main.async {
                    self.progressValue = 1.0
                    self.statusText = "全部下载完成 (\(doneTotal) 项)！已保存至 \(self.downloadDirName)"
                    self.isDownloading = false
                }
            } catch is CancellationError {
                self.queueLock.lock()
                self.pendingQueue.removeAll()
                self.queuedIds.removeAll()
                self.queueLock.unlock()
                DispatchQueue.main.async {
                    self.progressValue = 0
                    self.statusText = "下载已取消"
                    self.isDownloading = false
                }
            } catch {
                self.queueLock.lock()
                self.pendingQueue.removeAll()
                self.queuedIds.removeAll()
                self.queueLock.unlock()
                DispatchQueue.main.async {
                    self.progressValue = 0
                    self.statusText = "下载失败: \(error.localizedDescription)"
                    self.isDownloading = false
                }
            }
        }
    }
}

struct ContentView: View {
    @Environment(\.horizontalSizeClass) private var horizontalSizeClass
    @StateObject private var vm = ShareViewModel()
    @State private var showPicker = false
    @State private var showPhotoPicker = false
    @State private var showDirPicker = false
    @State private var selectedTab: Int = 0
    @State private var nickname: String = ""
    @State private var chatInput: String = ""
    @State private var copiedHint: Bool = false
    @State private var previewItem: RemoteFileItem?

    private var sharedTotalBytes: Int64 {
        vm.sharedFiles.reduce(0) { $0 + $1.size }
    }

    private var remoteTotalBytes: Int64 {
        vm.remoteFiles.reduce(0) { $0 + $1.size }
    }

    private var isRegularWidth: Bool {
        horizontalSizeClass == .regular
    }

    var body: some View {
        VStack(spacing: isRegularWidth ? 16 : 12) {
            // Top Brand Header
            HStack(spacing: 10) {
                ZStack {
                    RoundedRectangle(cornerRadius: 10, style: .continuous)
                        .fill(LinearGradient(
                            colors: [Color(red: 0.145, green: 0.388, blue: 0.922), Color(red: 0.063, green: 0.725, blue: 0.506)],
                            startPoint: .topLeading,
                            endPoint: .bottomTrailing
                        ))
                        .frame(width: 36, height: 36)
                    Image(systemName: "bolt.fill")
                        .font(.system(size: 16, weight: .bold))
                        .foregroundColor(.white)
                }

                VStack(alignment: .leading, spacing: 2) {
                    Text("局域网极速快传")
                        .font(.system(size: isRegularWidth ? 20 : 18, weight: .bold))
                        .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                    Text("免登录 · 局域网广播 · 6线程并发")
                        .font(.system(size: 11))
                        .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                }

                Spacer()

                Text("完全匿名")
                    .font(.system(size: 11, weight: .bold))
                    .foregroundColor(Color(red: 0.020, green: 0.588, blue: 0.412))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .background(Color(red: 0.063, green: 0.725, blue: 0.506).opacity(0.16))
                    .clipShape(Capsule())
                    .overlay(Capsule().stroke(Color(red: 0.204, green: 0.827, blue: 0.600).opacity(0.35), lineWidth: 1))
            }
            .padding(.top, 4)

            // Custom Pill Tab Bar (crisp blue selected state on both iPhone & iPad)
            HStack(spacing: 6) {
                Button {
                    selectedTab = 0
                } label: {
                    Text("文件传输")
                        .font(.system(size: 13, weight: .bold))
                        .foregroundColor(selectedTab == 0 ? .white : Color(red: 0.580, green: 0.639, blue: 0.722))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 9)
                        .background(selectedTab == 0 ? Color(red: 0.145, green: 0.388, blue: 0.922) : Color(red: 0.094, green: 0.133, blue: 0.216))
                        .clipShape(Capsule())
                }
                .buttonStyle(.plain)

                Button {
                    selectedTab = 1
                } label: {
                    Text("局域网聊天 (\(vm.chatMessages.count))")
                        .font(.system(size: 13, weight: .bold))
                        .foregroundColor(selectedTab == 1 ? .white : Color(red: 0.580, green: 0.639, blue: 0.722))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 9)
                        .background(selectedTab == 1 ? Color(red: 0.145, green: 0.388, blue: 0.922) : Color(red: 0.094, green: 0.133, blue: 0.216))
                        .clipShape(Capsule())
                }
                .buttonStyle(.plain)
            }
            .padding(4)
            .background(Color(red: 0.051, green: 0.075, blue: 0.129).opacity(0.88))
            .clipShape(Capsule())
            .overlay(Capsule().stroke(Color.white.opacity(0.10), lineWidth: 1))

            if selectedTab == 0 {
                if isRegularWidth {
                    HStack(spacing: 16) {
                        localShareCard
                        remoteFilesCard
                    }
                    .frame(maxHeight: .infinity)
                } else {
                    VStack(spacing: 12) {
                        localShareCard
                        remoteFilesCard
                    }
                    .frame(maxHeight: .infinity)
                }

                // Speed & Progress Card
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        Text(vm.statusText)
                            .font(.system(size: 12, weight: .bold))
                            .foregroundColor(Color(red: 0.886, green: 0.910, blue: 0.941))
                            .lineLimit(1)
                            .truncationMode(.middle)
                        Spacer()
                        Button("下载目录") {
                            showDirPicker = true
                        }
                        .font(.system(size: 11, weight: .bold))
                        .foregroundColor(Color(red: 0.145, green: 0.388, blue: 0.922))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 5)
                        .background(Color(red: 0.145, green: 0.388, blue: 0.922).opacity(0.20))
                        .clipShape(Capsule())

                        if vm.isDownloading {
                            Text("\(Int(vm.progressValue * 100))%")
                                .font(.system(size: 12, weight: .bold))
                                .foregroundColor(Color(red: 0.145, green: 0.388, blue: 0.922))
                            Button("取消") {
                                vm.cancelDownload()
                            }
                            .font(.system(size: 11, weight: .bold))
                            .foregroundColor(.white)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 5)
                            .background(Color(red: 0.937, green: 0.267, blue: 0.267))
                            .clipShape(Capsule())
                        }
                    }

                    ProgressView(value: vm.progressValue)
                        .tint(Color(red: 0.063, green: 0.725, blue: 0.506))
                }
                .padding(12)
                .background(Color(red: 0.051, green: 0.075, blue: 0.129).opacity(0.88))
                .cornerRadius(16)
                .overlay(RoundedRectangle(cornerRadius: 16).stroke(Color.white.opacity(0.10), lineWidth: 1))
            } else {
                chatCard
                    .frame(maxHeight: .infinity)
            }
        }
        .padding(isRegularWidth ? 20 : 14)
        .background(ZStack { Color(red: 0.027, green: 0.043, blue: 0.078); RadialGradient(colors: [Color(red: 0.145, green: 0.388, blue: 0.922).opacity(0.24), .clear], center: .topLeading, startRadius: 10, endRadius: 520); RadialGradient(colors: [Color(red: 0.024, green: 0.714, blue: 0.831).opacity(0.14), .clear], center: .bottomTrailing, startRadius: 10, endRadius: 420) }.ignoresSafeArea())
        .preferredColorScheme(.dark)
        .onAppear {
            if nickname.isEmpty {
                nickname = "匿名-\(String(vm.nodeId.prefix(4)))"
            }
            let tab = vm.importFromShareExtension(url: nil, senderName: nickname)
            if tab >= 0 { selectedTab = tab }
        }
        .onOpenURL { url in
            let tab = vm.importFromShareExtension(url: url, senderName: nickname)
            if tab >= 0 { selectedTab = tab }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            previewItem = nil
            vm.handleDidEnterBackground()
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willEnterForegroundNotification)) { _ in
            vm.handleWillEnterForeground()
            let tab = vm.importFromShareExtension(url: nil, senderName: nickname)
            if tab >= 0 { selectedTab = tab }
        }
        .onChange(of: vm.remoteFiles) { latest in
            if let currentPreview = previewItem, !latest.contains(where: { $0.id == currentPreview.id }) {
                previewItem = nil
            }
        }
        .sheet(item: $previewItem) { item in
            ImagePreviewSheet(item: item) {
                vm.startDownload(queue: [item])
            }
        }
        .sheet(isPresented: $showPhotoPicker) {
            PhotoLibraryPicker { urls in
                vm.addFiles(urls: urls)
            }
        }
    }

    private var localShareCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("本机分享")
                    .font(.system(size: 15, weight: .bold))
                    .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                Spacer()
                Button("+ 文件") {
                    showPicker = true
                }
                .font(.system(size: 12, weight: .bold))
                .foregroundColor(.white)
                .padding(.horizontal, 11)
                .padding(.vertical, 7)
                .background(Color(red: 0.063, green: 0.725, blue: 0.506))
                .clipShape(Capsule())
                .fileImporter(
                    isPresented: $showPicker,
                    allowedContentTypes: [.item],
                    allowsMultipleSelection: true
                ) { result in
                    if case .success(let urls) = result {
                        vm.addFiles(urls: urls)
                    }
                }

                Button("+ 相册") {
                    showPhotoPicker = true
                }
                .font(.system(size: 12, weight: .bold))
                .foregroundColor(.white)
                .padding(.horizontal, 11)
                .padding(.vertical, 7)
                .background(Color(red: 0.145, green: 0.388, blue: 0.922))
                .clipShape(Capsule())

                Button("清空") {
                    vm.clearShared()
                }
                .font(.system(size: 12, weight: .medium))
                .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                .padding(.horizontal, 12)
                .padding(.vertical, 7)
                .background(Color(red: 0.094, green: 0.133, blue: 0.216))
                .clipShape(Capsule())
            }

            Text(vm.sharedFiles.isEmpty
                 ? "未分享文件 · 端口: \(vm.serverPort)"
                 : "正在匿名分享 \(vm.sharedFiles.count) 个文件 (共 \(Protocol.formatSize(sharedTotalBytes))) · 端口: \(vm.serverPort)")
                .font(.system(size: 12))
                .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))

            if vm.sharedFiles.isEmpty {
                Spacer()
                Text("点击右上角「+ 相册」连选照片视频，或「+ 文件」\n同局域网设备打开即可匿名看见并极速下载")
                    .font(.system(size: 12))
                    .multilineTextAlignment(.center)
                    .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                    .frame(maxWidth: .infinity)
                Spacer()
            } else {
                ScrollView {
                    LazyVStack(spacing: 6) {
                        ForEach(vm.sharedFiles) { file in
                            HStack(spacing: 10) {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(file.name)
                                        .font(.system(size: 14, weight: .bold))
                                        .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                                        .lineLimit(1)
                                        .truncationMode(.middle)
                                    Text(Protocol.formatSize(file.size))
                                        .font(.system(size: 11))
                                        .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                                }
                                Spacer()
                                Button("移除") {
                                    vm.removeShared(fid: file.fid)
                                }
                                .font(.system(size: 11, weight: .medium))
                                .foregroundColor(Color(red: 0.992, green: 0.643, blue: 0.686))
                                .padding(.horizontal, 10)
                                .padding(.vertical, 6)
                                .background(Color(red: 0.937, green: 0.267, blue: 0.267).opacity(0.20))
                                .clipShape(Capsule())
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 8)
                            .background(Color(red: 0.075, green: 0.106, blue: 0.176))
                            .cornerRadius(10)
                        }
                    }
                }
            }
        }
        .padding(isRegularWidth ? 16 : 12)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Color(red: 0.051, green: 0.075, blue: 0.129).opacity(0.88))
        .cornerRadius(16)
        .overlay(RoundedRectangle(cornerRadius: 16).stroke(Color.white.opacity(0.10), lineWidth: 1))
    }

    private var remoteFilesCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("局域网可下载")
                    .font(.system(size: 15, weight: .bold))
                    .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                Spacer()
                Button("刷新") {
                    vm.refreshRemote()
                }
                .font(.system(size: 12, weight: .medium))
                .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                .padding(.horizontal, 12)
                .padding(.vertical, 7)
                .background(Color(red: 0.094, green: 0.133, blue: 0.216))
                .clipShape(Capsule())

                Button("全部下载") {
                    vm.startDownload(queue: vm.remoteFiles)
                }
                .font(.system(size: 12, weight: .bold))
                .foregroundColor(.white)
                .padding(.horizontal, 12)
                .padding(.vertical, 7)
                .background(Color(red: 0.145, green: 0.388, blue: 0.922))
                .clipShape(Capsule())
            }

            Text(vm.remoteFiles.isEmpty
                 ? "暂未发现局域网分享文件 (确保在同一 Wi-Fi)"
                 : "发现 \(vm.remoteFiles.count) 个可下载文件 (共 \(Protocol.formatSize(remoteTotalBytes)))")
                .font(.system(size: 12))
                .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))

            if vm.remoteFiles.isEmpty {
                Spacer()
                Text("暂未发现局域网分享文件\n确保设备处于同一 Wi-Fi 后点击「刷新」")
                    .font(.system(size: 12))
                    .multilineTextAlignment(.center)
                    .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                    .frame(maxWidth: .infinity)
                Spacer()
            } else {
                ScrollView {
                    LazyVStack(spacing: 6) {
                        ForEach(vm.remoteFiles) { item in
                            HStack(spacing: 10) {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(item.name)
                                        .font(.system(size: 14, weight: .bold))
                                        .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                                        .lineLimit(1)
                                        .truncationMode(.middle)
                                    Text(Protocol.formatSize(item.size))
                                        .font(.system(size: 11))
                                        .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                                }
                                Spacer()
                                if Protocol.isImageFile(item.name) {
                                    Button("预览") {
                                        previewItem = item
                                    }
                                    .font(.system(size: 12, weight: .bold))
                                    .foregroundColor(Color(red: 0.404, green: 0.910, blue: 0.976))
                                    .padding(.horizontal, 12)
                                    .padding(.vertical, 7)
                                    .background(Color(red: 0.118, green: 0.161, blue: 0.231))
                                    .clipShape(Capsule())
                                }
                                Button("下载") {
                                    vm.startDownload(queue: [item])
                                }
                                .font(.system(size: 12, weight: .bold))
                                .foregroundColor(.white)
                                .padding(.horizontal, 14)
                                .padding(.vertical, 7)
                                .background(Color(red: 0.063, green: 0.725, blue: 0.506))
                                .clipShape(Capsule())
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 8)
                            .background(Color(red: 0.075, green: 0.106, blue: 0.176))
                            .cornerRadius(10)
                        }
                    }
                }
            }
        }
        .padding(isRegularWidth ? 16 : 12)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Color(red: 0.051, green: 0.075, blue: 0.129).opacity(0.88))
        .cornerRadius(16)
        .overlay(RoundedRectangle(cornerRadius: 16).stroke(Color.white.opacity(0.10), lineWidth: 1))
        .fileImporter(
            isPresented: $showDirPicker,
            allowedContentTypes: [.folder],
            allowsMultipleSelection: false
        ) { result in
            if case .success(let urls) = result, let url = urls.first {
                vm.setCustomDownloadDir(url)
            }
        }
    }

    private var chatCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("局域网聊天")
                    .font(.system(size: 15, weight: .bold))
                    .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                if copiedHint {
                    Text("已复制")
                        .font(.system(size: 11, weight: .bold))
                        .foregroundColor(.white)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(Color(red: 0.063, green: 0.725, blue: 0.506))
                        .clipShape(Capsule())
                }
                Spacer()
                Text("在线节点: \(vm.onlinePeerCount)")
                    .font(.system(size: 11, weight: .bold))
                    .foregroundColor(Color(red: 0.020, green: 0.588, blue: 0.412))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(Color(red: 0.063, green: 0.725, blue: 0.506).opacity(0.16))
                    .clipShape(Capsule())
            }

            HStack(spacing: 8) {
                Text("昵称:")
                    .font(.system(size: 12))
                    .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                TextField("输入匿名昵称", text: $nickname)
                    .font(.system(size: 13))
                    .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 6)
                    .background(Color(red: 0.075, green: 0.106, blue: 0.176))
                    .cornerRadius(8)
            }

            Text("共 \(vm.chatMessages.count) 条消息 · 只要任意一人在线，历史记录自动同步")
                .font(.system(size: 11))
                .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))

            if vm.chatMessages.isEmpty {
                Spacer()
                Text("暂无聊天消息\n发送消息后将实时同步给同局域网在线设备")
                    .font(.system(size: 12))
                    .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                    .multilineTextAlignment(.center)
                    .frame(maxWidth: .infinity)
                Spacer()
            } else {
                ScrollViewReader { proxy in
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 8) {
                            ForEach(vm.chatMessages) { msg in
                                let isSelf = msg.senderId == vm.nodeId
                                VStack(alignment: .leading, spacing: 4) {
                                    HStack {
                                        Text("[\(formatChatTime(msg.ts))] \(msg.senderName)\(isSelf ? " (我)" : "")")
                                            .font(.system(size: 11, weight: .bold))
                                            .foregroundColor(isSelf
                                                ? Color(red: 0.020, green: 0.588, blue: 0.412)
                                                : Color(red: 0.145, green: 0.388, blue: 0.922))
                                        Spacer()
                                        Button("复制") {
                                            copyText(msg.text)
                                        }
                                        .font(.system(size: 11, weight: .medium))
                                        .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                                    }
                                    Text(msg.text)
                                        .font(.system(size: 14))
                                        .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                                        .textSelection(.enabled)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(.horizontal, 10)
                                .padding(.vertical, 7)
                                .background(Color(red: 0.075, green: 0.106, blue: 0.176))
                                .cornerRadius(10)
                                .contextMenu {
                                    Button("复制文本") {
                                        copyText(msg.text)
                                    }
                                }
                                .id(msg.id)
                            }
                        }
                    }
                    .onChange(of: vm.chatMessages.count) { _ in
                        if let lastId = vm.chatMessages.last?.id {
                            withAnimation {
                                proxy.scrollTo(lastId, anchor: .bottom)
                            }
                        }
                    }
                }
            }

            HStack(spacing: 8) {
                TextField("输入消息...", text: $chatInput)
                    .font(.system(size: 14))
                    .foregroundColor(Color(red: 0.973, green: 0.980, blue: 0.988))
                    .padding(.horizontal, 12)
                    .padding(.vertical, 9)
                    .background(Color(red: 0.075, green: 0.106, blue: 0.176))
                    .cornerRadius(10)
                    .onSubmit {
                        sendChatFromUi()
                    }
                Button("发送") {
                    sendChatFromUi()
                }
                .font(.system(size: 13, weight: .bold))
                .foregroundColor(.white)
                .padding(.horizontal, 16)
                .padding(.vertical, 9)
                .background(Color(red: 0.145, green: 0.388, blue: 0.922))
                .clipShape(Capsule())
            }
        }
        .padding(isRegularWidth ? 16 : 12)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Color(red: 0.051, green: 0.075, blue: 0.129).opacity(0.88))
        .cornerRadius(16)
        .overlay(RoundedRectangle(cornerRadius: 16).stroke(Color.white.opacity(0.10), lineWidth: 1))
    }

    private func copyText(_ text: String) {
        UIPasteboard.general.string = text
        copiedHint = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) {
            copiedHint = false
        }
    }

    private func sendChatFromUi() {
        let trimmed = chatInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        chatInput = ""
        vm.sendChat(senderName: nickname, text: trimmed)
    }

    private func formatChatTime(_ tsMs: Int64) -> String {
        let date = Date(timeIntervalSince1970: TimeInterval(tsMs) / 1000.0)
        let fmt = DateFormatter()
        fmt.dateFormat = "HH:mm:ss"
        return fmt.string(from: date)
    }
}

private struct ImagePreviewSheet: View {
    let item: RemoteFileItem
    let onDownload: () -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var uiImage: UIImage?
    @State private var statusMsg: String = "正在加载图片..."
    @State private var copied: Bool = false

    var body: some View {
        NavigationView {
            VStack(spacing: 12) {
                Text(statusMsg)
                    .font(.system(size: 12))
                    .foregroundColor(Color(red: 0.580, green: 0.639, blue: 0.722))
                    .padding(.top, 8)

                ZStack {
                    Color(red: 0.973, green: 0.980, blue: 0.988)
                    if let img = uiImage {
                        Image(uiImage: img)
                            .resizable()
                            .scaledToFit()
                            .padding(8)
                    } else {
                        ProgressView()
                            .tint(.white)
                    }
                }
                .cornerRadius(12)
                .frame(maxWidth: .infinity, maxHeight: .infinity)

                HStack(spacing: 12) {
                    Button(copied ? "已复制图片" : "复制图片") {
                        if let img = uiImage {
                            UIPasteboard.general.image = img
                            copied = true
                        }
                    }
                    .disabled(uiImage == nil)
                    .font(.system(size: 14, weight: .bold))
                    .foregroundColor(.white)
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                    .background(uiImage == nil ? Color.gray : Color(red: 0.145, green: 0.388, blue: 0.922))
                    .cornerRadius(12)

                    Button("下载保存") {
                        onDownload()
                        dismiss()
                    }
                    .font(.system(size: 14, weight: .bold))
                    .foregroundColor(.white)
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 12)
                    .background(Color(red: 0.063, green: 0.725, blue: 0.506))
                    .cornerRadius(12)
                }
            }
            .padding(16)
            .navigationTitle(item.name)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("关闭") { dismiss() }
                }
            }
            .onAppear { loadImage() }
        }
        .preferredColorScheme(.dark)
    }

    private func loadImage() {
        let encodedFid = item.fid.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? item.fid
        guard let url = URL(string: "http://\(item.ip):\(item.port)/file/\(encodedFid)") else {
            statusMsg = "无效地址"
            return
        }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 15)
        URLSession.shared.dataTask(with: req) { data, _, err in
            DispatchQueue.main.async {
                if let err = err {
                    statusMsg = "加载失败: \(err.localizedDescription)"
                    return
                }
                guard let data = data, let img = UIImage(data: data) else {
                    statusMsg = "无法解码图片"
                    return
                }
                uiImage = img
                statusMsg = "\(Int(img.size.width))×\(Int(img.size.height)) · \(Protocol.formatSize(item.size))"
            }
        }.resume()
    }
}

private struct PhotoLibraryPicker: UIViewControllerRepresentable {
    let onPicked: ([URL]) -> Void

    func makeUIViewController(context: Context) -> PHPickerViewController {
        var config = PHPickerConfiguration(photoLibrary: .shared())
        config.selectionLimit = 0
        config.filter = .any(of: [.images, .videos])
        let picker = PHPickerViewController(configuration: config)
        picker.delegate = context.coordinator
        return picker
    }

    func updateUIViewController(_ uiViewController: PHPickerViewController, context: Context) {}

    func makeCoordinator() -> Coordinator {
        Coordinator(onPicked: onPicked)
    }

    final class Coordinator: NSObject, PHPickerViewControllerDelegate {
        let onPicked: ([URL]) -> Void

        init(onPicked: @escaping ([URL]) -> Void) {
            self.onPicked = onPicked
        }

        func picker(_ picker: PHPickerViewController, didFinishPicking results: [PHPickerResult]) {
            picker.dismiss(animated: true)
            guard !results.isEmpty else { return }

            let group = DispatchGroup()
            let lock = NSLock()
            var orderedUrls: [URL?] = Array(repeating: nil, count: results.count)
            let batchDir = FileManager.default.temporaryDirectory
                .appendingPathComponent("LanSharePicker", isDirectory: true)
                .appendingPathComponent(UUID().uuidString.prefix(8).lowercased(), isDirectory: true)
            try? FileManager.default.createDirectory(at: batchDir, withIntermediateDirectories: true)

            for (idx, res) in results.enumerated() {
                let provider = res.itemProvider
                let typeId = provider.registeredTypeIdentifiers.first ?? UTType.item.identifier
                group.enter()
                provider.loadFileRepresentation(forTypeIdentifier: typeId) { srcUrl, _ in
                    defer { group.leave() }
                    guard let srcUrl = srcUrl else { return }
                    let rawExt = srcUrl.pathExtension.lowercased()
                    let isHeic = (rawExt == "heic" || rawExt == "heif")

                    if isHeic,
                       let img = UIImage(contentsOfFile: srcUrl.path),
                       let jpgData = img.jpegData(compressionQuality: 0.92) {
                        let baseStem = srcUrl.deletingPathExtension().lastPathComponent
                        lock.lock()
                        let dstUrl = Self.uniqueFileURL(in: batchDir, fileName: "\(baseStem).jpg")
                        try? jpgData.write(to: dstUrl)
                        orderedUrls[idx] = dstUrl
                        lock.unlock()
                        return
                    }

                    let cleanName = srcUrl.lastPathComponent
                    lock.lock()
                    let dstUrl = Self.uniqueFileURL(in: batchDir, fileName: cleanName)
                    do {
                        try FileManager.default.copyItem(at: srcUrl, to: dstUrl)
                        orderedUrls[idx] = dstUrl
                    } catch { }
                    lock.unlock()
                }
            }

            group.notify(queue: .main) {
                let urls = orderedUrls.compactMap { $0 }
                if !urls.isEmpty {
                    self.onPicked(urls)
                }
            }
        }

        private static func uniqueFileURL(in dir: URL, fileName: String) -> URL {
            var candidate = dir.appendingPathComponent(fileName)
            if !FileManager.default.fileExists(atPath: candidate.path) {
                return candidate
            }
            let stem = candidate.deletingPathExtension().lastPathComponent
            let ext = candidate.pathExtension
            var seq = 1
            while FileManager.default.fileExists(atPath: candidate.path) {
                let next = ext.isEmpty ? "\(stem) (\(seq))" : "\(stem) (\(seq)).\(ext)"
                candidate = dir.appendingPathComponent(next)
                seq += 1
            }
            return candidate
        }
    }
}
