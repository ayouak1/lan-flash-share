import SwiftUI
import Darwin

@main
struct LanFlashShareApp: App {
    init() {
        Darwin.signal(SIGPIPE, SIG_IGN)
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
        }
    }
}
