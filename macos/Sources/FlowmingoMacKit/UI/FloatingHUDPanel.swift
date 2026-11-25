#if os(macOS)
import AppKit
import FlowmingoCore
import SwiftUI

/// Manages the non-activating floating HUD NSPanel that displays recording status,
/// live waveform, silent mic warning, transcription progress, and proactive retry status.
@MainActor
public final class FloatingHUDWindowController {
    private let panel: NSPanel
    private let hostingView: NSHostingView<FloatingHUDView>

    public init(appState: AppState) {
        let rootView = FloatingHUDView(appState: appState)
        let hosting = NSHostingView(rootView: rootView)
        hosting.sizingOptions = [.intrinsicContentSize]
        self.hostingView = hosting

        let hudPanel = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 420, height: 92),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        hudPanel.level = .floating
        hudPanel.isFloatingPanel = true
        hudPanel.hidesOnDeactivate = false
        hudPanel.isOpaque = false
        hudPanel.backgroundColor = .clear
        hudPanel.hasShadow = true
        hudPanel.ignoresMouseEvents = false
        hudPanel.isMovableByWindowBackground = true
        hudPanel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        hudPanel.contentView = hosting
        self.panel = hudPanel
    }

    public func show() {
        resizeAndPosition()
        panel.orderFrontRegardless()
    }

    public func hide() {
        panel.orderOut(nil)
    }

    public func resizeAndPosition() {
        hostingView.layoutSubtreeIfNeeded()
        let fittingSize = hostingView.fittingSize
        let width = max(340, min(560, fittingSize.width))
        let height = max(64, fittingSize.height)
        panel.setContentSize(NSSize(width: width, height: height))

        let targetScreen = NSScreen.main ?? NSScreen.screens.first
        guard let visibleFrame = targetScreen?.visibleFrame else {
            return
        }
        let originX = visibleFrame.midX - (width / 2.0)
        let originY = visibleFrame.minY + 42.0
        panel.setFrameOrigin(NSPoint(x: originX, y: originY))
    }
}

public struct FloatingHUDView: View {
    @ObservedObject var appState: AppState
    @State private var pulseActive = false

    public var body: some View {
        Group {
            switch appState.hudState {
            case .idle:
                EmptyView()
            case .recording(_, _, let silentWarning):
                recordingCard(
                    micName: appState.activeMicName,
                    isSilent: silentWarning || appState.isSilentWarningActive
                )
            case .transcribing(let recordId):
                transcribingCard(recordId: recordId)
            case .retrying(let recordId, let errorKind, _, let nextRetryAt):
                retryingCard(recordId: recordId, errorKind: errorKind, nextRetryAt: nextRetryAt)
            case .actionRequired(_, let errorKind, _):
                actionRequiredCard(errorKind: errorKind)
            case .completed:
                completedCard
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 12)
        .background(cardBackground)
        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .strokeBorder(borderColor, lineWidth: 1.2)
        )
        .padding(8)
        .onAppear {
            withAnimation(.easeInOut(duration: 0.75).repeatForever(autoreverses: true)) {
                pulseActive = true
            }
        }
        .onChange(of: appState.isSilentWarningActive) { _, _ in
            appState.scheduleHUDResize()
        }
        .onChange(of: appState.hudState) { _, _ in
            appState.scheduleHUDResize()
        }
    }

    private var cardBackground: some ShapeStyle {
        if case .recording(_, _, let silent) = appState.hudState,
           silent || appState.isSilentWarningActive {
            return AnyShapeStyle(Color(nsColor: .windowBackgroundColor).opacity(0.96))
        }
        return AnyShapeStyle(.ultraThickMaterial)
    }

    private var borderColor: Color {
        switch appState.hudState {
        case .recording(_, _, let silent):
            return (silent || appState.isSilentWarningActive)
                ? Color.orange.opacity(0.85)
                : Color.red.opacity(0.45)
        case .retrying:
            return Color.orange.opacity(0.7)
        case .actionRequired:
            return Color.red.opacity(0.75)
        case .completed:
            return Color.green.opacity(0.6)
        default:
            return Color.primary.opacity(0.15)
        }
    }

    private func recordingCard(micName: String, isSilent: Bool) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 12) {
                Circle()
                    .fill(isSilent ? Color.orange : Color.red)
                    .frame(width: 10, height: 10)
                    .scaleEffect(pulseActive ? 1.25 : 0.85)
                    .opacity(pulseActive ? 1.0 : 0.45)

                Text(Self.formatDuration(appState.recordingElapsedSeconds))
                    .font(.system(.subheadline, design: .monospaced).weight(.semibold))
                    .foregroundStyle(.primary)

                waveformBars(isSilent: isSilent)

                Spacer(minLength: 4)

                Button("取消") {
                    appState.cancelRecordingManually()
                }
                .buttonStyle(.bordered)
                .controlSize(.small)

                Button("完成") {
                    appState.toggleRecordingManually()
                }
                .buttonStyle(.borderedProminent)
                .tint(.red)
                .controlSize(.small)
            }

            HStack(spacing: 8) {
                Image(systemName: isSilent ? "exclamationmark.triangle.fill" : "mic.fill")
                    .foregroundStyle(isSilent ? Color.orange : Color.secondary)
                    .font(.caption)

                if isSilent {
                    Text("連續 3 秒未偵測到聲音（\(micName)）")
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(.orange)
                        .lineLimit(1)
                } else {
                    Text("麥克風：\(micName) · 右 Option 結束 · Esc 取消")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }

                Spacer(minLength: 4)

                if isSilent {
                    quickMicSwitcher
                }
            }
        }
        .frame(minWidth: 380)
    }

    private func waveformBars(isSilent: Bool) -> some View {
        HStack(alignment: .center, spacing: 2.5) {
            ForEach(Array(appState.waveformLevels.enumerated()), id: \.offset) { _, level in
                Capsule()
                    .fill(isSilent ? Color.orange.opacity(0.65) : Color.red.opacity(0.85))
                    .frame(width: 3, height: max(4, CGFloat(level) * 24))
            }
        }
        .frame(height: 26)
        .animation(.linear(duration: 0.06), value: appState.waveformLevels)
    }

    private var quickMicSwitcher: some View {
        Menu("切換麥克風") {
            Button("系統預設麥克風") {
                appState.updateSelectedMicrophone(uid: "")
            }
            Divider()
            ForEach(appState.availableMicrophones) { device in
                Button {
                    appState.updateSelectedMicrophone(uid: device.id)
                } label: {
                    if appState.selectedMicrophoneUID == device.id {
                        Label(device.name, systemImage: "checkmark")
                    } else {
                        Text(device.name)
                    }
                }
            }
        }
        .menuStyle(.borderlessButton)
        .font(.caption.weight(.medium))
        .fixedSize()
    }

    private func transcribingCard(recordId: UUID) -> some View {
        HStack(spacing: 10) {
            ProgressView()
                .controlSize(.small)
            Text("正在轉錄與書面整理中...")
                .font(.subheadline.weight(.medium))
            Spacer(minLength: 8)
            Button("取消") {
                appState.cancelTranscriptionOrRetry(id: recordId)
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
        }
        .frame(minWidth: 320)
    }

    private func retryingCard(
        recordId: UUID,
        errorKind: TranscriptionErrorKind,
        nextRetryAt: Date?
    ) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "arrow.clockwise.circle.fill")
                .foregroundStyle(.orange)
                .font(.title3)

            VStack(alignment: .leading, spacing: 3) {
                Text(errorKind.userFacingSummary)
                    .font(.caption.weight(.semibold))
                    .lineLimit(2)
                if let nextRetryAt {
                    TimelineView(.periodic(from: .now, by: 1)) { context in
                        let remaining = max(0, Int(ceil(nextRetryAt.timeIntervalSince(context.date))))
                        Text(remaining > 0 ? "將於 \(remaining) 秒後自動重試（音檔已完整保留）" : "正在自動重試...")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            Spacer(minLength: 4)

            Button("停止重試") {
                appState.cancelTranscriptionOrRetry(id: recordId)
            }
            .buttonStyle(.bordered)
            .controlSize(.small)

            Button("立即重試") {
                appState.retryRecord(id: recordId)
            }
            .buttonStyle(.borderedProminent)
            .tint(.orange)
            .controlSize(.small)

            Button {
                appState.dismissHUD()
            } label: {
                Image(systemName: "xmark")
            }
            .buttonStyle(.plain)
            .help("僅隱藏提示視窗")
        }
        .frame(minWidth: 420)
    }

    private func actionRequiredCard(errorKind: TranscriptionErrorKind) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "exclamationmark.octagon.fill")
                .foregroundStyle(.red)
                .font(.title3)

            VStack(alignment: .leading, spacing: 3) {
                Text("需要處理：\(errorKind.userFacingSummary)")
                    .font(.caption.weight(.semibold))
                    .lineLimit(2)
                Text("原始音檔已完整保留於歷史紀錄。")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            Spacer(minLength: 4)

            Button("開啟設定") {
                appState.dismissHUD()
                appState.openSettingsWindow()
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)

            Button {
                appState.dismissHUD()
            } label: {
                Image(systemName: "xmark")
            }
            .buttonStyle(.plain)
        }
        .frame(minWidth: 380)
    }

    private var completedCard: some View {
        HStack(spacing: 8) {
            Image(systemName: "checkmark.circle.fill")
                .foregroundStyle(.green)
            Text("轉錄完成")
                .font(.subheadline.weight(.medium))
        }
        .frame(minWidth: 160)
    }

    private static func formatDuration(_ seconds: TimeInterval) -> String {
        let total = max(0, Int(seconds))
        let minutes = total / 60
        let remainingSeconds = total % 60
        return String(format: "%02d:%02d", minutes, remainingSeconds)
    }
}
#endif
