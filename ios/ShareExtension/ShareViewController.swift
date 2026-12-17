import UIKit
import UniformTypeIdentifiers

final class ShareViewController: UIViewController {
    private let appGroupId = "group.com.lanflash.share"

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = UIColor.systemBackground.withAlphaComponent(0.95)
        let label = UILabel()
        label.text = "正在导入到局域网极速快传..."
        label.font = .systemFont(ofSize: 15, weight: .medium)
        label.textAlignment = .center
        label.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(label)
        NSLayoutConstraint.activate([
            label.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            label.centerYAnchor.constraint(equalTo: view.centerYAnchor)
        ])
        processSharedItems()
    }

    private func processSharedItems() {
        guard let items = extensionContext?.inputItems as? [NSExtensionItem] else {
            finishAndOpen(textParam: nil)
            return
        }

        let group = DispatchGroup()
        let lock = NSLock()
        var collectedTexts: [String] = []

        let stagingDir = FileManager.default
            .containerURL(forSecurityApplicationGroupIdentifier: appGroupId)?
            .appendingPathComponent("IncomingShare", isDirectory: true)
        if let dir = stagingDir {
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        }

        for item in items {
            guard let providers = item.attachments else { continue }
            for provider in providers {
                if provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
                    group.enter()
                    provider.loadItem(forTypeIdentifier: UTType.fileURL.identifier, options: nil) { data, _ in
                        defer { group.leave() }
                        if let url = data as? URL, let dir = stagingDir {
                            self.copyToStaging(source: url, dir: dir)
                        }
                    }
                } else if provider.hasItemConformingToTypeIdentifier(UTType.image.identifier) {
                    group.enter()
                    provider.loadItem(forTypeIdentifier: UTType.image.identifier, options: nil) { data, _ in
                        defer { group.leave() }
                        guard let dir = stagingDir else { return }
                        if let url = data as? URL {
                            self.copyToStaging(source: url, dir: dir)
                        } else if let img = data as? UIImage, let png = img.pngData() {
                            let dest = dir.appendingPathComponent("Share_\(Int(Date().timeIntervalSince1970 * 1000)).png")
                            try? png.write(to: dest)
                        }
                    }
                } else if provider.hasItemConformingToTypeIdentifier(UTType.data.identifier) {
                    group.enter()
                    provider.loadFileRepresentation(forTypeIdentifier: UTType.data.identifier) { url, _ in
                        defer { group.leave() }
                        if let url = url, let dir = stagingDir {
                            self.copyToStaging(source: url, dir: dir)
                        }
                    }
                } else if provider.hasItemConformingToTypeIdentifier(UTType.url.identifier) {
                    group.enter()
                    provider.loadItem(forTypeIdentifier: UTType.url.identifier, options: nil) { data, _ in
                        defer { group.leave() }
                        if let url = data as? URL {
                            lock.lock()
                            collectedTexts.append(url.absoluteString)
                            lock.unlock()
                        }
                    }
                } else if provider.hasItemConformingToTypeIdentifier(UTType.plainText.identifier) {
                    group.enter()
                    provider.loadItem(forTypeIdentifier: UTType.plainText.identifier, options: nil) { data, _ in
                        defer { group.leave() }
                        if let str = data as? String, !str.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                            lock.lock()
                            collectedTexts.append(str)
                            lock.unlock()
                        }
                    }
                }
            }
        }

        group.notify(queue: .main) {
            let joined = collectedTexts.joined(separator: "\n")
            if !joined.isEmpty, let ud = UserDefaults(suiteName: self.appGroupId) {
                ud.set(joined, forKey: "PendingShareText")
                ud.synchronize()
            }
            self.finishAndOpen(textParam: joined.isEmpty ? nil : joined)
        }
    }

    private func copyToStaging(source: URL, dir: URL) {
        let accessed = source.startAccessingSecurityScopedResource()
        defer { if accessed { source.stopAccessingSecurityScopedResource() } }
        var dest = dir.appendingPathComponent(source.lastPathComponent)
        if FileManager.default.fileExists(atPath: dest.path) {
            dest = dir.appendingPathComponent("\(Int(Date().timeIntervalSince1970))_\(source.lastPathComponent)")
        }
        try? FileManager.default.copyItem(at: source, to: dest)
    }

    private func finishAndOpen(textParam: String?) {
        var urlStr = "lanflash://share"
        if let t = textParam, let enc = t.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            urlStr += "?text=\(enc)"
        }
        if let url = URL(string: urlStr) {
            var responder: UIResponder? = self
            while let r = responder {
                if let app = r as? UIApplication {
                    app.open(url, options: [:], completionHandler: nil)
                    break
                }
                responder = r.next
            }
        }
        extensionContext?.completeRequest(returningItems: nil, completionHandler: nil)
    }
}
