#if os(macOS)
import AppKit
import Combine
import FlowmingoCore
import Foundation

public struct StorageSummary: Sendable, Equatable {
    public let totalAudioBytes: Int64
    public let completedAudioBytes: Int64
    public let protectedAudioBytes: Int64
    public let completedAudioCount: Int
    public let protectedAudioCount: Int

    public static let empty = StorageSummary(
        totalAudioBytes: 0,
        completedAudioBytes: 0,
        protectedAudioBytes: 0,
        completedAudioCount: 0,
        protectedAudioCount: 0
    )
}

public struct NoInputPopupState: Identifiable, Sendable, Equatable {
    public let id: UUID
    public let record: RecordingRecord
    public let title: String
    public let subtitle: String

    public init(record: RecordingRecord, title: String, subtitle: String) {
        self.id = record.id
        self.record = record
        self.title = title
        self.subtitle = subtitle
    }
}

/// Central @MainActor state wiring FlowmingoCore's DictationCoordinator to macOS system services and SwiftUI views.
@MainActor
public final class AppState: ObservableObject {
    public static let defaultModels: [String] = [
        "gemini-3.5-flash-lite",
        "gemini-3.6-flash",
        "gemini-3.8-flash",
        "gemini-4-hydrogen",
        "gemini-2.5-flash-lite"
    ]

    enum DefaultsKey {
        static let selectedModel = "flowmingo.selectedModel"
        static let selectedMicrophoneUID = "flowmingo.selectedMicrophoneUID"
        static let restoreClipboard = "flowmingo.restoreClipboardAfterPaste"
        static let gistAutoSyncEnabled = "flowmingo.gistAutoSyncEnabled"
        static let gistId = "flowmingo.gistId"
        static let gistLastETag = "flowmingo.gistLastETag"
        static let gistLastSyncedAt = "flowmingo.gistLastSyncedAt"
        static let gistSyncIntervalSeconds = "flowmingo.gistSyncIntervalSeconds"
    }

    @Published public var hudState: HUDState = .idle
    @Published public var recordingElapsedSeconds: TimeInterval = 0
    @Published public var waveformLevels: [Float] = Array(repeating: 0.06, count: 24)
    @Published public var activeMicName = "系統預設麥克風"
    @Published public var availableMicrophones: [AudioInputDevice] = []
    @Published public var selectedMicrophoneUID = ""
    @Published public var isSilentWarningActive = false
    @Published public var isOnline = true
    @Published public var noInputPopup: NoInputPopupState?
    @Published public var records: [RecordingRecord] = []
    @Published public var dictionaryEntries: [DictionaryEntry] = []
    @Published public var selectedModel = GeminiAudioProvider.defaultModel
    @Published public var restoreClipboardAfterPaste = true
    @Published public var storageSummary: StorageSummary = .empty
    @Published public var crashRecoveryBanner: String?
    @Published public var lastStatusMessage: String?
    @Published public var hotkeyActive = false
    @Published public var isDictionarySyncing = false
    @Published public var dictionarySyncStatus: String?
    @Published public var lastDictionarySyncAt: Date?
    @Published public var hasGistToken = false
    @Published public var gistId = ""
    @Published public var gistAutoSyncEnabled = true

    public let permissionManager = PermissionManager()
    public let playbackController = AudioPlaybackController()
    public let keychainStore = KeychainStore()
    public let httpClient = MacURLSessionHTTPClient()

    let vault: SQLiteRecordingVault?
    let vaultOpenError: String?
    let provider: DynamicGeminiProvider
    let audioCapture: MacAudioCaptureEngine
    let textInserter: MacTextInserter
    var dictionarySyncEngine: GitHubGistDictionarySyncEngine?
    var gistLastETag = ""
    public var gistSyncIntervalSeconds = GistSyncConfiguration.defaultSyncIntervalSeconds
    var coordinator: DictationCoordinator?
    var hotkeyManager: MacHotkeyManager?
    var networkMonitor: MacNetworkMonitor?
    var hudWindowController: FloatingHUDWindowController?
    var noInputWindowController: NoInputCopyWindowController?
    private var windowPresenter: AppWindowPresenter?

    public var openSettingsHandler: (@MainActor () -> Void)?
    public var openHistoryHandler: (@MainActor () -> Void)?

    nonisolated(unsafe) var elapsedTimerTask: Task<Void, Never>?
    nonisolated(unsafe) var retryLoopTask: Task<Void, Never>?
    nonisolated(unsafe) var hudAutoHideTask: Task<Void, Never>?
    nonisolated(unsafe) var audioMeterTask: Task<Void, Never>?
    nonisolated(unsafe) var dictionarySyncLoopTask: Task<Void, Never>?
    private var hasStarted = false

    public var pendingRetryCount: Int {
        records.filter {
            $0.status == .retryingScheduled || $0.status == .failedActionRequired
        }.count
    }

    public var activeRetryCount: Int {
        records.filter {
            $0.status == .retryingScheduled || $0.status == .transcribing || $0.status == .recordedPending
        }.count
    }

    public init() {
        let defaults = UserDefaults.standard
        let savedModel = defaults.string(forKey: DefaultsKey.selectedModel) ?? GeminiAudioProvider.defaultModel
        let savedMicUID = defaults.string(forKey: DefaultsKey.selectedMicrophoneUID) ?? ""
        let savedRestore = defaults.object(forKey: DefaultsKey.restoreClipboard) as? Bool ?? true
        let savedGistAutoSync = defaults.object(forKey: DefaultsKey.gistAutoSyncEnabled) as? Bool ?? true
        let savedGistId = defaults.string(forKey: DefaultsKey.gistId) ?? ""
        let savedGistETag = defaults.string(forKey: DefaultsKey.gistLastETag) ?? ""
        let savedGistSyncedAt = defaults.object(forKey: DefaultsKey.gistLastSyncedAt) as? Date
        let savedInterval = defaults.double(forKey: DefaultsKey.gistSyncIntervalSeconds)

        self.selectedModel = savedModel
        self.selectedMicrophoneUID = savedMicUID
        self.restoreClipboardAfterPaste = savedRestore
        self.gistAutoSyncEnabled = savedGistAutoSync
        self.gistId = savedGistId
        self.gistLastETag = savedGistETag
        self.lastDictionarySyncAt = savedGistSyncedAt
        self.gistSyncIntervalSeconds = savedInterval > 0
            ? savedInterval
            : GistSyncConfiguration.defaultSyncIntervalSeconds
        let storedGistToken = (try? keychainStore.loadGistToken()) ?? ""
        self.hasGistToken = !storedGistToken.isEmpty

        self.provider = DynamicGeminiProvider(initialModel: savedModel, httpClient: httpClient)
        self.audioCapture = MacAudioCaptureEngine(selectedDeviceUID: savedMicUID.isEmpty ? nil : savedMicUID)
        self.textInserter = MacTextInserter(restoreClipboard: savedRestore)

        let vaultResult = Self.openVault()
        self.vault = vaultResult.vault
        self.vaultOpenError = vaultResult.errorMessage
        if let openedVault = vaultResult.vault {
            self.dictionarySyncEngine = GitHubGistDictionarySyncEngine(
                vault: openedVault,
                httpClient: httpClient
            )
        } else {
            self.dictionarySyncEngine = nil
        }

        configureCoordinatorAndMonitors()
    }

    deinit {
        elapsedTimerTask?.cancel()
        retryLoopTask?.cancel()
        hudAutoHideTask?.cancel()
        audioMeterTask?.cancel()
        dictionarySyncLoopTask?.cancel()
    }

    public func startIfNeeded() {
        guard !hasStarted else {
            return
        }
        hasStarted = true

        let presenter = AppWindowPresenter(appState: self)
        windowPresenter = presenter
        openHistoryHandler = { [weak presenter] in
            presenter?.showHistoryWindow()
        }
        openSettingsHandler = { [weak presenter] in
            presenter?.showSettingsWindow()
        }

        hudWindowController = FloatingHUDWindowController(appState: self)
        noInputWindowController = NoInputCopyWindowController(appState: self)

        refreshMicrophones()
        permissionManager.refresh()
        startHotkeyCapture()
        startAudioMeterStream()
        networkMonitor?.start()
        startRetryLoop()
        startDictionarySyncLoop()

        Task { [weak self] in
            await self?.runBootstrapAndInitialLoad()
        }
    }

    public func openHistoryWindow() {
        startIfNeeded()
        windowPresenter?.showHistoryWindow()
    }

    public func openSettingsWindow() {
        startIfNeeded()
        windowPresenter?.showSettingsWindow()
    }

    public func startHotkeyCapture() {
        guard let hotkeyManager else {
            return
        }
        hotkeyActive = hotkeyManager.start()
    }

    public func refreshMicrophones() {
        let devices = audioCapture.availableMicrophones()
        availableMicrophones = devices
        if let resolved = MacAudioDeviceCatalog.resolveDevice(
            preferredUID: selectedMicrophoneUID.isEmpty ? nil : selectedMicrophoneUID
        ) {
            activeMicName = resolved.name
        } else {
            activeMicName = "系統預設麥克風"
        }
    }

    public func updateSelectedMicrophone(uid: String) {
        selectedMicrophoneUID = uid
        UserDefaults.standard.set(uid, forKey: DefaultsKey.selectedMicrophoneUID)
        let preferredUID = uid.isEmpty ? nil : uid

        if case .recording(let recordId, _, _) = hudState {
            Task { @MainActor [weak self] in
                guard let self else {
                    return
                }
                do {
                    let newMicName = try await self.audioCapture.switchActiveInputDevice(uid: preferredUID)
                    if let coordinator = self.coordinator {
                        await coordinator.resetSilentWatchdog(micDeviceName: newMicName)
                    }
                    self.activeMicName = newMicName
                    self.isSilentWarningActive = false
                    self.hudState = .recording(
                        recordId: recordId,
                        micDeviceName: newMicName,
                        silentWarning: false
                    )
                    self.scheduleHUDResize()
                    self.lastStatusMessage = "已即時切換麥克風至：\(newMicName)"
                } catch {
                    self.lastStatusMessage = "切換麥克風失敗：\(error.localizedDescription)"
                }
            }
        } else {
            audioCapture.selectMicrophone(uid: preferredUID)
            refreshMicrophones()
        }
    }

    public func updateSelectedModel(_ model: String) {
        let trimmed = model.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return
        }
        selectedModel = trimmed
        UserDefaults.standard.set(trimmed, forKey: DefaultsKey.selectedModel)
        provider.updateModel(trimmed)
    }

    public func updateRestoreClipboard(_ enabled: Bool) {
        restoreClipboardAfterPaste = enabled
        UserDefaults.standard.set(enabled, forKey: DefaultsKey.restoreClipboard)
        textInserter.setRestoreClipboard(enabled)
    }

    public func dismissHUD() {
        hudAutoHideTask?.cancel()
        if case .recording = hudState {
            return
        }
        hudState = .idle
        hudWindowController?.hide()
    }

    public func dismissNoInputPopup() {
        noInputPopup = nil
        noInputWindowController?.hide()
    }

    private func configureCoordinatorAndMonitors() {
        guard let vault else {
            let detail = vaultOpenError ?? "未知錯誤"
            lastStatusMessage = "無法初始化本機資料庫：\(detail)"
            return
        }

        let dependencies = DictationCoordinatorDependencies(
            vault: vault,
            provider: provider,
            audioCapture: audioCapture,
            audioCompressor: MacAudioCompressor(),
            focusDetector: MacFocusDetector(),
            textInserter: textInserter,
            apiKeyProvider: keychainStore
        )

        let coordinator = DictationCoordinator(
            dependencies: dependencies,
            onHUDStateChange: { [weak self] state in
                await MainActor.run {
                    self?.handleHUDUpdate(state)
                }
            },
            onDeliveryEvent: { [weak self] event in
                await MainActor.run {
                    self?.handleDeliveryEvent(event)
                }
            }
        )
        self.coordinator = coordinator

        hotkeyManager = MacHotkeyManager { [weak self] action in
            Task { @MainActor [weak self] in
                await self?.handleHotkeyAction(action)
            }
        }

        networkMonitor = MacNetworkMonitor(coordinator: coordinator) { [weak self] connectivity in
            Task { @MainActor [weak self] in
                self?.isOnline = (connectivity == .online)
            }
        }
    }

    private static func openVault() -> (vault: SQLiteRecordingVault?, errorMessage: String?) {
        let fileManager = FileManager.default
        let appSupport = fileManager.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? fileManager.temporaryDirectory
        let rootDir = appSupport.appendingPathComponent("Flowmingo", isDirectory: true)
        let dbURL = rootDir.appendingPathComponent("flowmingo.sqlite")
        let recordingsDir = rootDir.appendingPathComponent("recordings", isDirectory: true)
        do {
            let opened = try SQLiteRecordingVault(databaseURL: dbURL, recordingsDirectoryURL: recordingsDir)
            return (opened, nil)
        } catch {
            return (nil, error.localizedDescription)
        }
    }
}
#endif
