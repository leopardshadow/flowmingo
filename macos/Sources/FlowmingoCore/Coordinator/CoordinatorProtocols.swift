import Foundation

public struct AudioCaptureStartInfo: Sendable, Equatable {
    public let micDeviceName: String?

    public init(micDeviceName: String? = nil) {
        self.micDeviceName = micDeviceName
    }
}

public struct AudioCaptureStopInfo: Sendable, Equatable {
    public let durationSeconds: Double
    public let fileSizeBytes: Int64

    public init(durationSeconds: Double, fileSizeBytes: Int64) {
        self.durationSeconds = durationSeconds
        self.fileSizeBytes = fileSizeBytes
    }
}

public protocol AudioCapturing: Sendable {
    func startPreRoll() async
    func discardPreRoll() async
    func startRecording(to fileURL: URL) async throws -> AudioCaptureStartInfo
    func stopRecording() async throws -> AudioCaptureStopInfo
    func cancelRecording() async throws -> AudioCaptureStopInfo
}

public protocol AudioCompressing: Sendable {
    func compressToM4A(sourceURL: URL, destinationURL: URL) async throws
}

public struct FocusContext: Sendable, Equatable {
    public let isTextInputFocused: Bool
    public let appBundleId: String?

    public init(isTextInputFocused: Bool, appBundleId: String? = nil) {
        self.isTextInputFocused = isTextInputFocused
        self.appBundleId = appBundleId
    }
}

public protocol FocusDetecting: Sendable {
    func currentFocus() async -> FocusContext
}

public protocol TextInserting: Sendable {
    func insertText(_ text: String) async throws
}

public protocol APIKeyProviding: Sendable {
    func currentAPIKey() async -> String?
}

public protocol ClockProviding: Sendable {
    func now() -> Date
    func monotonicTime() -> TimeInterval
}

public struct SystemClock: ClockProviding {
    public init() {}

    public func now() -> Date {
        Date()
    }

    public func monotonicTime() -> TimeInterval {
        ProcessInfo.processInfo.systemUptime
    }
}

public enum HUDState: Sendable, Equatable {
    case idle
    case recording(recordId: UUID, micDeviceName: String?, silentWarning: Bool)
    case transcribing(recordId: UUID)
    case retrying(recordId: UUID, errorKind: TranscriptionErrorKind, errorMessage: String, nextRetryAt: Date?)
    case actionRequired(recordId: UUID, errorKind: TranscriptionErrorKind, errorMessage: String)
    case completed(recordId: UUID)
}

public enum DeliveryEvent: Sendable, Equatable {
    case pasted(RecordingRecord)
    case showCopyPopup(RecordingRecord)
    case showDelayedNotification(RecordingRecord)
    case cancelledDiscarded
    case cancelledSaved(RecordingRecord)
    case transcriptionScheduledForRetry(record: RecordingRecord, errorKind: TranscriptionErrorKind)
    case transcriptionActionRequired(record: RecordingRecord, errorKind: TranscriptionErrorKind)
}

public struct DictationCoordinatorDependencies: Sendable {
    public let vault: RecordingVaulting
    public let provider: TranscriptionProvider
    public let audioCapture: AudioCapturing
    public let audioCompressor: AudioCompressing?
    public let focusDetector: FocusDetecting
    public let textInserter: TextInserting
    public let apiKeyProvider: APIKeyProviding
    public let clock: ClockProviding
    public let retryPolicy: ProactiveRetryPolicy
    public let cancelSaveThresholdSeconds: TimeInterval

    public init(
        vault: RecordingVaulting,
        provider: TranscriptionProvider,
        audioCapture: AudioCapturing,
        audioCompressor: AudioCompressing? = nil,
        focusDetector: FocusDetecting,
        textInserter: TextInserting,
        apiKeyProvider: APIKeyProviding,
        clock: ClockProviding = SystemClock(),
        retryPolicy: ProactiveRetryPolicy = ProactiveRetryPolicy(),
        cancelSaveThresholdSeconds: TimeInterval = 2.0
    ) {
        self.vault = vault
        self.provider = provider
        self.audioCapture = audioCapture
        self.audioCompressor = audioCompressor
        self.focusDetector = focusDetector
        self.textInserter = textInserter
        self.apiKeyProvider = apiKeyProvider
        self.clock = clock
        self.retryPolicy = retryPolicy
        self.cancelSaveThresholdSeconds = cancelSaveThresholdSeconds
    }
}
