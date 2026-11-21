#if os(macOS)
import AppKit
import SwiftUI

/// Reliable single-instance NSWindowController presenter for History and Settings windows.
/// Works immediately at launch without relying on MenuBarExtra `.onAppear`.
@MainActor
public final class AppWindowPresenter {
    private unowned let appState: AppState
    private var historyWindowController: NSWindowController?
    private var settingsWindowController: NSWindowController?

    public init(appState: AppState) {
        self.appState = appState
    }

    public func showHistoryWindow() {
        let controller = historyWindowController ?? makeWindowController(
            title: "Flowmingo 歷史紀錄",
            size: NSSize(width: 860, height: 620),
            minSize: NSSize(width: 760, height: 540),
            rootView: HistoryView(appState: appState)
        )
        historyWindowController = controller
        present(controller)
    }

    public func showSettingsWindow() {
        let controller = settingsWindowController ?? makeWindowController(
            title: "Flowmingo 設定",
            size: NSSize(width: 720, height: 560),
            minSize: NSSize(width: 660, height: 500),
            rootView: SettingsView(appState: appState)
        )
        settingsWindowController = controller
        present(controller)
    }

    private func makeWindowController<Content: View>(
        title: String,
        size: NSSize,
        minSize: NSSize,
        rootView: Content
    ) -> NSWindowController {
        let hostingController = NSHostingController(rootView: rootView)
        let window = NSWindow(
            contentRect: NSRect(origin: .zero, size: size),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = title
        window.minSize = minSize
        window.isReleasedWhenClosed = false
        window.contentViewController = hostingController
        window.center()
        return NSWindowController(window: window)
    }

    private func present(_ controller: NSWindowController) {
        NSApp.activate()
        controller.showWindow(nil)
        controller.window?.makeKeyAndOrderFront(nil)
    }
}
#endif
