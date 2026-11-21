#if os(macOS)
import FlowmingoCore
import SwiftUI

public struct SettingsView: View {
    @ObservedObject var appState: AppState

    public init(appState: AppState) {
        self.appState = appState
    }

    public var body: some View {
        TabView {
            GeneralSettingsTab(appState: appState)
                .tabItem {
                    Label("一般設定", systemImage: "gearshape")
                }

            DictionarySettingsTab(appState: appState)
                .tabItem {
                    Label("個人字典", systemImage: "book.closed")
                }

            StorageSettingsTab(appState: appState)
                .tabItem {
                    Label("儲存管理", systemImage: "internaldrive")
                }

            PermissionsOnboardingTab(
                appState: appState,
                permissionManager: appState.permissionManager
            )
            .tabItem {
                Label("權限與引導", systemImage: "checkmark.shield")
            }
        }
        .padding(16)
    }
}

private struct GeneralSettingsTab: View {
    @ObservedObject var appState: AppState
    @State private var apiKeyInput = ""
    @State private var hasStoredKey = false
    @State private var isTestingConnection = false
    @State private var connectionMessage: String?
    @State private var connectionSucceeded = false
    @State private var customModelInput = ""

    var body: some View {
        Form {
            Section("Gemini API 金鑰（安全儲存於 macOS Keychain）") {
                HStack {
                    SecureField(hasStoredKey ? "已儲存金鑰（輸入新金鑰以覆寫）" : "輸入 Gemini API Key", text: $apiKeyInput)
                        .textFieldStyle(.roundedBorder)

                    Button("儲存") {
                        saveAPIKey()
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(apiKeyInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)

                    if hasStoredKey {
                        Button("清除", role: .destructive) {
                            clearAPIKey()
                        }
                        .buttonStyle(.bordered)
                    }
                }

                HStack {
                    Button {
                        testConnection()
                    } label: {
                        if isTestingConnection {
                            ProgressView()
                                .controlSize(.small)
                        } else {
                            Text("測試連線")
                        }
                    }
                    .disabled(isTestingConnection)

                    if let connectionMessage {
                        Text(connectionMessage)
                            .font(.caption)
                            .foregroundStyle(connectionSucceeded ? .green : .red)
                    }
                }
            }

            Section("AI 模型") {
                Picker("Gemini 模型", selection: Binding(
                    get: {
                        AppState.defaultModels.contains(appState.selectedModel)
                            ? appState.selectedModel
                            : "__custom__"
                    },
                    set: { selection in
                        if selection != "__custom__" {
                            appState.updateSelectedModel(selection)
                            customModelInput = selection
                        }
                    }
                )) {
                    ForEach(AppState.defaultModels, id: \.self) { model in
                        Text(model).tag(model)
                    }
                    Text("自訂模型...").tag("__custom__")
                }

                HStack {
                    TextField("自訂模型 ID（例如 gemini-3.5-flash-lite）", text: $customModelInput)
                        .textFieldStyle(.roundedBorder)
                    Button("套用") {
                        appState.updateSelectedModel(customModelInput)
                    }
                    .disabled(customModelInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }

            Section("麥克風與貼上行為") {
                HStack {
                    Picker("錄音輸入裝置", selection: Binding(
                        get: { appState.selectedMicrophoneUID },
                        set: { appState.updateSelectedMicrophone(uid: $0) }
                    )) {
                        Text("系統預設麥克風").tag("")
                        ForEach(appState.availableMicrophones) { device in
                            Text(device.name).tag(device.id)
                        }
                    }

                    Button {
                        appState.refreshMicrophones()
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                    .help("重新掃描麥克風")
                }

                Toggle("自動貼上後還原原剪貼簿內容（Transient Clipboard）", isOn: Binding(
                    get: { appState.restoreClipboardAfterPaste },
                    set: { appState.updateRestoreClipboard($0) }
                ))
            }
        }
        .formStyle(.grouped)
        .onAppear {
            loadInitialValues()
        }
    }

    private func loadInitialValues() {
        customModelInput = appState.selectedModel
        appState.refreshMicrophones()
        if let existing = try? appState.keychainStore.loadAPIKey(), !existing.isEmpty {
            hasStoredKey = true
        } else {
            hasStoredKey = false
        }
    }

    private func saveAPIKey() {
        do {
            try appState.keychainStore.saveAPIKey(apiKeyInput)
            hasStoredKey = true
            apiKeyInput = ""
            connectionSucceeded = true
            connectionMessage = "API Key 已安全儲存於 Keychain。"
        } catch {
            connectionSucceeded = false
            connectionMessage = error.localizedDescription
        }
    }

    private func clearAPIKey() {
        do {
            try appState.keychainStore.deleteAPIKey()
            hasStoredKey = false
            apiKeyInput = ""
            connectionSucceeded = true
            connectionMessage = "已清除儲存的 API Key。"
        } catch {
            connectionSucceeded = false
            connectionMessage = error.localizedDescription
        }
    }

    private func testConnection() {
        isTestingConnection = true
        connectionMessage = nil
        let candidateKey = apiKeyInput.trimmingCharacters(in: .whitespacesAndNewlines)

        Task { @MainActor in
            let keyToTest: String
            if !candidateKey.isEmpty {
                keyToTest = candidateKey
            } else {
                keyToTest = (try? appState.keychainStore.loadAPIKey()) ?? ""
            }

            do {
                let result = try await appState.httpClient.testGeminiConnection(
                    apiKey: keyToTest,
                    model: appState.selectedModel
                )
                connectionSucceeded = true
                connectionMessage = result
            } catch let error as TranscriptionError {
                connectionSucceeded = false
                connectionMessage = error.kind.userFacingSummary
            } catch {
                connectionSucceeded = false
                connectionMessage = error.localizedDescription
            }
            isTestingConnection = false
        }
    }
}
#endif
