#if os(macOS)
import FlowmingoCore
import SwiftUI

struct DictionarySyncCardView: View {
    @ObservedObject var appState: AppState
    @State private var tokenInput = ""
    @State private var tokenFeedback: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            headerRow
            tokenRow
            gistIdRow
            controlsRow
            statusFooter
        }
        .padding(12)
        .background(.quaternary.opacity(0.45), in: RoundedRectangle(cornerRadius: 10))
        .onAppear {
            appState.refreshGistTokenStatus()
        }
    }

    private var headerRow: some View {
        HStack(spacing: 8) {
            Image(systemName: "arrow.triangle.2.circlepath.icloud")
                .foregroundStyle(.tint)
            Text("GitHub Gist 跨平台同步")
                .font(.subheadline.weight(.semibold))
            Spacer()
            if appState.hasGistToken {
                Text("已設定 Token")
                    .font(.caption2.weight(.medium))
                    .foregroundStyle(.green)
            } else {
                Text("未設定")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }

    private var tokenRow: some View {
        HStack(spacing: 8) {
            SecureField(
                appState.hasGistToken
                    ? "已儲存 GitHub Token（輸入新 Token 以覆寫）"
                    : "輸入 GitHub Classic PAT（僅需 gist 權限）",
                text: $tokenInput
            )
            .textFieldStyle(.roundedBorder)

            Button("儲存 Token") {
                saveToken()
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)
            .disabled(tokenInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)

            if appState.hasGistToken {
                Button("清除", role: .destructive) {
                    clearToken()
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
            }
        }
    }

    private var gistIdRow: some View {
        HStack(spacing: 8) {
            Text("Gist ID")
                .font(.caption)
                .foregroundStyle(.secondary)
                .frame(width: 48, alignment: .leading)

            TextField(
                "選填，留空將自動偵測或建立 Secret Gist",
                text: Binding(
                    get: { appState.gistId },
                    set: { appState.updateGistId($0) }
                )
            )
            .textFieldStyle(.roundedBorder)
        }
    }

    private var controlsRow: some View {
        HStack(spacing: 12) {
            Toggle(
                "每 5 分鐘自動同步",
                isOn: Binding(
                    get: { appState.gistAutoSyncEnabled },
                    set: { appState.updateGistAutoSyncEnabled($0) }
                )
            )
            .toggleStyle(.checkbox)

            Spacer()

            Button {
                Task { @MainActor in
                    await appState.syncDictionaryNow()
                }
            } label: {
                if appState.isDictionarySyncing {
                    HStack(spacing: 6) {
                        ProgressView()
                            .controlSize(.small)
                        Text("同步中…")
                    }
                } else {
                    Text("立即同步")
                }
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
            .disabled(appState.isDictionarySyncing || !appState.hasGistToken)
        }
    }

    @ViewBuilder
    private var statusFooter: some View {
        let message = tokenFeedback ?? appState.dictionarySyncStatus
        if message != nil || appState.lastDictionarySyncAt != nil {
            HStack(spacing: 8) {
                if let message {
                    Text(message)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                }
                Spacer()
                if let syncedAt = appState.lastDictionarySyncAt {
                    Text("最後同步：\(Self.formatTimestamp(syncedAt))")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .monospacedDigit()
                }
            }
        }
    }

    private func saveToken() {
        do {
            try appState.saveGistToken(tokenInput)
            tokenInput = ""
            tokenFeedback = nil
        } catch {
            tokenFeedback = error.localizedDescription
        }
    }

    private func clearToken() {
        do {
            try appState.clearGistToken()
            tokenInput = ""
            tokenFeedback = nil
        } catch {
            tokenFeedback = error.localizedDescription
        }
    }

    private static func formatTimestamp(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.dateStyle = .none
        formatter.timeStyle = .short
        return formatter.string(from: date)
    }
}
#endif
