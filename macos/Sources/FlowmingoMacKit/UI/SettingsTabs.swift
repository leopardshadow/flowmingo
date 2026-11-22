#if os(macOS)
import AppKit
import FlowmingoCore
import SwiftUI
import UniformTypeIdentifiers

struct DictionarySettingsTab: View {
    @ObservedObject var appState: AppState
    @State private var editingEntry: DictionaryEntry?
    @State private var isCreatingNew = false
    @State private var statusBanner: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("個人字典（專有名詞、發音別名與語境備註）")
                    .font(.headline)
                Spacer()
                Button("匯入 JSON") {
                    importJSON()
                }
                Button("匯出 JSON") {
                    exportJSON()
                }
                Button("新增詞條") {
                    isCreatingNew = true
                }
                .buttonStyle(.borderedProminent)
            }

            DictionarySyncCardView(appState: appState)

            if let statusBanner {
                Text(statusBanner)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            if appState.dictionaryEntries.isEmpty {
                VStack(spacing: 8) {
                    Spacer()
                    Text("尚未建立任何個人字典詞條")
                        .font(.subheadline.weight(.medium))
                    Text("可新增專案名稱、技術名詞或常見聽錯別名，讓 Gemini 精準輸出大小寫。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                }
                .frame(maxWidth: .infinity)
            } else {
                List {
                    ForEach(appState.dictionaryEntries) { entry in
                        dictionaryRow(entry)
                    }
                }
                .listStyle(.inset(alternatesRowBackgrounds: true))
            }
        }
        .task {
            await appState.refreshDictionary()
        }
        .sheet(isPresented: $isCreatingNew) {
            DictionaryEntryEditorSheet(entry: nil) { newEntry in
                appState.saveDictionaryEntry(newEntry)
            }
        }
        .sheet(item: $editingEntry) { existing in
            DictionaryEntryEditorSheet(entry: existing) { updated in
                appState.saveDictionaryEntry(updated)
            }
        }
    }

    private func dictionaryRow(_ entry: DictionaryEntry) -> some View {
        HStack(spacing: 10) {
            Toggle("", isOn: Binding(
                get: { entry.enabled },
                set: { newValue in
                    var updated = entry
                    updated.enabled = newValue
                    appState.saveDictionaryEntry(updated)
                }
            ))
            .labelsHidden()

            VStack(alignment: .leading, spacing: 2) {
                Text(entry.term)
                    .font(.body.weight(.medium))
                    .foregroundStyle(entry.enabled ? .primary : .secondary)
                if !entry.hints.isEmpty {
                    Text("別名：\(entry.hints.joined(separator: ", "))")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                if let note = entry.note, !note.isEmpty {
                    Text("備註：\(note)")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }

            Spacer()

            Button("編輯") {
                editingEntry = entry
            }
            .buttonStyle(.bordered)
            .controlSize(.small)

            Button("刪除", role: .destructive) {
                appState.deleteDictionaryEntry(id: entry.id)
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
        }
        .padding(.vertical, 2)
    }

    private func exportJSON() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.json]
        panel.nameFieldStringValue = "flowmingo-dictionary.json"
        guard panel.runModal() == .OK, let url = panel.url else {
            return
        }
        do {
            let data = try appState.exportDictionaryJSON()
            try data.write(to: url, options: .atomic)
            statusBanner = "已匯出 \(appState.dictionaryEntries.count) 筆字典詞條。"
        } catch {
            statusBanner = "匯出失敗：\(error.localizedDescription)"
        }
    }

    private func importJSON() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.json]
        panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url else {
            return
        }
        Task { @MainActor in
            do {
                let data = try Data(contentsOf: url)
                let count = try await appState.importDictionaryJSON(from: data)
                statusBanner = "已成功匯入 \(count) 筆字典詞條。"
            } catch {
                statusBanner = "匯入失敗：\(error.localizedDescription)"
            }
        }
    }
}

private struct DictionaryEntryEditorSheet: View {
    let entry: DictionaryEntry?
    let onSave: (DictionaryEntry) -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var term = ""
    @State private var hintsText = ""
    @State private var note = ""
    @State private var enabled = true

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(entry == nil ? "新增個人字典詞條" : "編輯個人字典詞條")
                .font(.headline)

            Form {
                TextField("標準拼法（term）", text: $term)
                TextField("常見發音別名（以逗號分隔）", text: $hintsText)
                TextField("備註（選填）", text: $note)
                Toggle("啟用此詞條", isOn: $enabled)
            }
            .formStyle(.grouped)

            HStack {
                Spacer()
                Button("取消") {
                    dismiss()
                }
                Button("儲存") {
                    let separators = CharacterSet(charactersIn: ",，、")
                    let parsedHints = hintsText
                        .components(separatedBy: separators)
                        .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                        .filter { !$0.isEmpty }
                    let cleanedNote = note.trimmingCharacters(in: .whitespacesAndNewlines)
                    var result = entry ?? DictionaryEntry(term: term.trimmingCharacters(in: .whitespacesAndNewlines))
                    result.term = term.trimmingCharacters(in: .whitespacesAndNewlines)
                    result.hints = parsedHints
                    result.note = cleanedNote.isEmpty ? nil : cleanedNote
                    result.enabled = enabled
                    onSave(result)
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
                .disabled(term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(18)
        .frame(width: 440)
        .onAppear {
            if let entry {
                term = entry.term
                hintsText = entry.hints.joined(separator: ", ")
                note = entry.note ?? ""
                enabled = entry.enabled
            }
        }
    }
}

struct StorageSettingsTab: View {
    @ObservedObject var appState: AppState
    @State private var showCleanConfirmation = false
    @State private var cleanupResultMessage: String?

    var body: some View {
        Form {
            Section("本機音檔磁碟使用量") {
                LabeledContent("總音檔容量") {
                    Text(ByteCountFormatter.string(
                        fromByteCount: appState.storageSummary.totalAudioBytes,
                        countStyle: .file
                    ))
                    .monospacedDigit()
                }
                LabeledContent("已完成錄音音檔（\(appState.storageSummary.completedAudioCount) 筆）") {
                    Text(ByteCountFormatter.string(
                        fromByteCount: appState.storageSummary.completedAudioBytes,
                        countStyle: .file
                    ))
                    .monospacedDigit()
                }
                LabeledContent("受保護音檔（待重試 / 失敗 / 已取消：\(appState.storageSummary.protectedAudioCount) 筆）") {
                    Text(ByteCountFormatter.string(
                        fromByteCount: appState.storageSummary.protectedAudioBytes,
                        countStyle: .file
                    ))
                    .monospacedDigit()
                    .foregroundStyle(.orange)
                }
            }

            Section("安全清理工具") {
                Text("系統永遠不會自動刪除失敗、待重試或已取消的錄音音檔。您可選擇僅清理「已完成」紀錄的音檔，文字逐字稿仍會完整保留。")
                    .font(.caption)
                    .foregroundStyle(.secondary)

                HStack {
                    Button("僅清理已完成錄音的音檔（保留文字）", role: .destructive) {
                        showCleanConfirmation = true
                    }
                    .disabled(appState.storageSummary.completedAudioCount == 0)

                    Button("開啟錄音資料夾") {
                        appState.revealRecordingsFolder()
                    }
                }

                if let cleanupResultMessage {
                    Text(cleanupResultMessage)
                        .font(.caption)
                        .foregroundStyle(.green)
                }
            }
        }
        .formStyle(.grouped)
        .task {
            await appState.refreshRecords()
        }
        .alert("確認清理已完成錄音的音檔？", isPresented: $showCleanConfirmation) {
            Button("取消", role: .cancel) {}
            Button("確認清理", role: .destructive) {
                Task { @MainActor in
                    let count = await appState.cleanCompletedAudioOnly()
                    cleanupResultMessage = "已安全清理 \(count) 筆已完成錄音的音檔，所有文字與未完成音檔均未受影響。"
                }
            }
        } message: {
            Text("只會刪除狀態為「已完成」的本機音檔；潤飾後文字、原始逐字稿，以及所有失敗或已取消的音檔都將完整保留。")
        }
    }
}

struct PermissionsOnboardingTab: View {
    @ObservedObject var appState: AppState
    @ObservedObject var permissionManager: PermissionManager

    var body: some View {
        Form {
            Section("必要系統權限") {
                permissionRow(
                    title: "麥克風（Microphone）",
                    description: "用於錄製語音並即時偵測 3 秒無聲警告。",
                    granted: permissionManager.microphoneStatus == .granted,
                    onRequest: {
                        Task { _ = await permissionManager.requestMicrophoneAccess() }
                    },
                    onOpenSettings: { permissionManager.openMicrophoneSettings() }
                )

                permissionRow(
                    title: "輔助使用（Accessibility）",
                    description: "用於偵測游標是否位於可輸入框，並在輸入框內自動貼上文字。",
                    granted: permissionManager.accessibilityGranted,
                    onRequest: { permissionManager.requestAccessibilityPrompt() },
                    onOpenSettings: { permissionManager.openAccessibilitySettings() }
                )

                permissionRow(
                    title: "輸入監控（Input Monitoring）",
                    description: "用於全域偵測 Right Option (⌥) 單擊開關錄製與 Esc 取消。",
                    granted: permissionManager.inputMonitoringGranted,
                    onRequest: { permissionManager.requestInputMonitoringPrompt() },
                    onOpenSettings: { permissionManager.openInputMonitoringSettings() }
                )

                HStack {
                    Button("重新檢查權限狀態") {
                        permissionManager.refresh()
                        appState.startHotkeyCapture()
                    }
                    Spacer()
                    Text(appState.hotkeyActive ? "全域快捷鍵已啟用" : "全域快捷鍵尚未啟用")
                        .font(.caption)
                        .foregroundStyle(appState.hotkeyActive ? .green : .orange)
                }
            }

            Section("快速使用說明") {
                Text("1. 單擊 Right Option (⌥) 開始錄音，再單擊一次結束並自動整理。")
                Text("2. 錄音中按 Esc：< 2 秒直接取消忽略；>= 2 秒保留音檔至歷史紀錄，可隨時補轉文字。")
                Text("3. 若游標不在文字輸入框，Flowmingo 會彈出複製卡片而不會盲目貼上。")
                Text("4. 斷網或 API 暫時異常時，音檔已 Write-Ahead 安全存檔並會自動重試補送。")
            }
            .font(.caption)
        }
        .formStyle(.grouped)
        .onAppear {
            permissionManager.refresh()
        }
    }

    private func permissionRow(
        title: String,
        description: String,
        granted: Bool,
        onRequest: @escaping () -> Void,
        onOpenSettings: @escaping () -> Void
    ) -> some View {
        HStack(alignment: .center, spacing: 10) {
            Image(systemName: granted ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                .foregroundStyle(granted ? .green : .orange)

            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.subheadline.weight(.medium))
                Text(description)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            if !granted {
                Button("請求權限", action: onRequest)
                    .controlSize(.small)
                Button("系統設定", action: onOpenSettings)
                    .controlSize(.small)
            } else {
                Text("已授權")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.green)
            }
        }
    }
}
#endif
