#if os(macOS)
import AppKit
import FlowmingoCore
import FlowmingoMacKit
import SwiftUI

@main
public struct FlowmingoApp: App {
    @StateObject private var appState: AppState

    public init() {
        let state = AppState()
        _appState = StateObject(wrappedValue: state)
        Task { @MainActor in
            state.startIfNeeded()
        }
    }

    public var body: some Scene {
        MenuBarExtra {
            MenuBarContentView(appState: appState)
        } label: {
            Image(systemName: menuBarIconName)
        }
    }

    private var menuBarIconName: String {
        switch appState.hudState {
        case .recording(_, _, let silent):
            return (silent || appState.isSilentWarningActive)
                ? "exclamationmark.triangle.fill"
                : "waveform.circle.fill"
        case .transcribing:
            return "ellipsis.circle.fill"
        case .retrying, .actionRequired:
            return "exclamationmark.circle.fill"
        case .idle, .completed:
            return appState.pendingRetryCount > 0 ? "mic.badge.exclamationmark" : "mic.fill"
        }
    }
}

private struct MenuBarContentView: View {
    @ObservedObject var appState: AppState

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(statusLine)
                .font(.caption)
                .foregroundStyle(.secondary)

            if !appState.isOnline {
                Text("網路離線中（錄音將安全保存並於連線後補送）")
                    .font(.caption2)
                    .foregroundStyle(.orange)
            }

            if appState.pendingRetryCount > 0 {
                Text("待補送 / 需處理紀錄：\(appState.pendingRetryCount) 筆")
                    .font(.caption2)
                    .foregroundStyle(.orange)
            }

            Divider()

            Button(isRecording ? "停止錄音並轉錄 (右 ⌥)" : "開始錄音 (右 ⌥)") {
                appState.toggleRecordingManually()
            }

            if isRecording {
                Button("取消錄音 (Esc)") {
                    appState.cancelRecordingManually()
                }
            }

            if case .transcribing(let recordId) = appState.hudState {
                Button("取消目前轉錄（保留音檔）") {
                    appState.cancelTranscriptionOrRetry(id: recordId)
                }
            }

            if appState.activeRetryCount > 0 {
                Button("停止所有自動重試（\(appState.activeRetryCount) 筆，保留音檔）") {
                    appState.stopAllPendingRetries()
                }
            }

            Divider()

            Button("歷史紀錄...") {
                appState.openHistoryWindow()
            }

            Button("設定與個人字典...") {
                appState.openSettingsWindow()
            }

            if !appState.hotkeyActive {
                Button("重新啟用全域快捷鍵") {
                    appState.permissionManager.refresh()
                    appState.startHotkeyCapture()
                }
            }

            Divider()

            Button("結束 Flowmingo") {
                NSApplication.shared.terminate(nil)
            }
            .keyboardShortcut("q")
        }
    }

    private var isRecording: Bool {
        if case .recording = appState.hudState {
            return true
        }
        return false
    }

    private var statusLine: String {
        switch appState.hudState {
        case .idle:
            return appState.hotkeyActive
                ? "待命中 · 單擊 Right Option (⌥) 開始錄音"
                : "待命中 · 請於設定授予輸入監控權限以啟用右 Option"
        case .recording:
            return "正在錄音中 · \(appState.activeMicName)"
        case .transcribing:
            return "正在轉錄與書面整理..."
        case .retrying:
            return "排程自動重試中..."
        case .actionRequired:
            return "需要檢查 API Key 或麥克風設定"
        case .completed:
            return "最近一筆轉錄已完成"
        }
    }
}
#endif
