#if os(macOS)
import AppKit
import FlowmingoCore
import SwiftUI

/// Floating non-activating copy card shown when the cursor is not in a text input field
/// or when a delayed background retry completes.
@MainActor
public final class NoInputCopyWindowController {
    private let panel: NSPanel
    private let hostingView: NSHostingView<NoInputCopyView>

    public init(appState: AppState) {
        let rootView = NoInputCopyView(appState: appState)
        self.hostingView = NSHostingView(rootView: rootView)

        let copyPanel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 420, height: 240),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        copyPanel.level = .floating
        copyPanel.isFloatingPanel = true
        copyPanel.hidesOnDeactivate = false
        copyPanel.isOpaque = false
        copyPanel.backgroundColor = .clear
        copyPanel.hasShadow = true
        copyPanel.isMovableByWindowBackground = true
        copyPanel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        copyPanel.contentView = hostingView
        self.panel = copyPanel
    }

    public func show() {
        positionPanel()
        panel.orderFrontRegardless()
    }

    public func hide() {
        panel.orderOut(nil)
    }

    private func positionPanel() {
        let width: CGFloat = 420
        let height: CGFloat = 248
        panel.setContentSize(NSSize(width: width, height: height))

        let targetScreen = NSScreen.main ?? NSScreen.screens.first
        guard let visibleFrame = targetScreen?.visibleFrame else {
            return
        }
        let originX = visibleFrame.maxX - width - 24.0
        let originY = visibleFrame.maxY - height - 24.0
        panel.setFrameOrigin(NSPoint(x: originX, y: originY))
    }
}

public struct NoInputCopyView: View {
    @ObservedObject var appState: AppState
    @State private var showRawTranscript = false
    @State private var copiedFeedback = false

    public var body: some View {
        Group {
            if let popup = appState.noInputPopup {
                contentView(popup: popup)
            } else {
                EmptyView()
            }
        }
        .padding(16)
        .frame(width: 404, height: 232)
        .background(.ultraThickMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .strokeBorder(Color.accentColor.opacity(0.35), lineWidth: 1)
        )
        .padding(8)
        .onChange(of: appState.noInputPopup?.id) { _, _ in
            showRawTranscript = false
            copiedFeedback = false
        }
    }

    private func contentView(popup: NoInputPopupState) -> some View {
        let activeText = showRawTranscript
            ? (popup.record.rawTranscript ?? "")
            : (popup.record.polishedText ?? popup.record.rawTranscript ?? "")

        return VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(popup.title)
                        .font(.headline)
                    Text(popup.subtitle)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button {
                    appState.dismissNoInputPopup()
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
            }

            Picker("文字版本", selection: $showRawTranscript) {
                Text("潤飾後文字").tag(false)
                Text("原始逐字稿").tag(true)
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            ScrollView {
                Text(activeText.isEmpty ? "（無可顯示文字）" : activeText)
                    .font(.body)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(8)
            .background(Color(nsColor: .textBackgroundColor).opacity(0.75))
            .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))

            actionRow(activeText: activeText, popupId: popup.id)
        }
    }

    private func actionRow(activeText: String, popupId: UUID) -> some View {
        HStack {
            Button("檢視歷史") {
                appState.dismissNoInputPopup()
                appState.openHistoryWindow()
            }
            .buttonStyle(.bordered)
            .controlSize(.small)

            Spacer()

            Button("關閉") {
                appState.dismissNoInputPopup()
            }
            .buttonStyle(.bordered)
            .controlSize(.small)

            Button {
                let dismissedId = popupId
                appState.copyToClipboard(activeText)
                copiedFeedback = true
                Task { @MainActor in
                    try? await Task.sleep(for: .milliseconds(550))
                    copiedFeedback = false
                    if appState.noInputPopup?.id == dismissedId {
                        appState.dismissNoInputPopup()
                    }
                }
            } label: {
                Label(
                    copiedFeedback ? "已複製" : "複製文字",
                    systemImage: copiedFeedback ? "checkmark" : "doc.on.doc"
                )
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)
            .disabled(activeText.isEmpty)
        }
    }
}
#endif
