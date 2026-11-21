import FlowmingoCore
import Foundation

actor MockAudioCapture: AudioCapturing {
    var preRollStartCount = 0
    var preRollDiscardCount = 0
    var activeFileURL: URL?
    var micDeviceName: String? = "MacBook Pro Microphone"
    var bytesToWrite = Data("mock-caf-audio-frames-12345".utf8)
    var nextStopDuration: Double = 3.5
    var shouldFailStart = false

    func setNextStopDuration(_ duration: Double) {
        nextStopDuration = duration
    }

    func setBytesToWrite(_ data: Data) {
        bytesToWrite = data
    }

    func setShouldFailStart(_ fail: Bool) {
        shouldFailStart = fail
    }

    func startPreRoll() async {
        preRollStartCount += 1
    }

    func discardPreRoll() async {
        preRollDiscardCount += 1
    }

    func startRecording(to fileURL: URL) async throws -> AudioCaptureStartInfo {
        if shouldFailStart {
            throw NSError(domain: "MockAudioCapture", code: 500, userInfo: [
                NSLocalizedDescriptionKey: "Simulated microphone start failure"
            ])
        }
        activeFileURL = fileURL
        try bytesToWrite.write(to: fileURL)
        return AudioCaptureStartInfo(micDeviceName: micDeviceName)
    }

    func stopRecording() async throws -> AudioCaptureStopInfo {
        let size = Int64(bytesToWrite.count)
        activeFileURL = nil
        return AudioCaptureStopInfo(durationSeconds: nextStopDuration, fileSizeBytes: size)
    }

    func cancelRecording() async throws -> AudioCaptureStopInfo {
        let size = Int64(bytesToWrite.count)
        activeFileURL = nil
        return AudioCaptureStopInfo(durationSeconds: nextStopDuration, fileSizeBytes: size)
    }
}

actor MockAudioCompressor: AudioCompressing {
    var shouldFail = false
    var compressedBytes = Data("mock-m4a-compressed".utf8)
    var compressCallCount = 0
    var lastDestinationURL: URL?

    func compressToM4A(sourceURL: URL, destinationURL: URL) async throws {
        compressCallCount += 1
        lastDestinationURL = destinationURL
        _ = sourceURL
        if shouldFail {
            throw VaultError.fileSystemError("Simulated compression failure")
        }
        try compressedBytes.write(to: destinationURL)
    }
}

actor MockFocusDetector: FocusDetecting {
    var focus: FocusContext

    init(focus: FocusContext = FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes")) {
        self.focus = focus
    }

    func setFocus(_ newFocus: FocusContext) {
        focus = newFocus
    }

    func currentFocus() async -> FocusContext {
        focus
    }
}

actor MockTextInserter: TextInserting {
    private(set) var pastedTexts: [String] = []
    var shouldThrow = false

    func insertText(_ text: String) async throws {
        if shouldThrow {
            throw NSError(domain: "MockTextInserter", code: 1)
        }
        pastedTexts.append(text)
    }
}

actor MockAPIKeyProvider: APIKeyProviding {
    var apiKey: String?

    init(apiKey: String? = "valid-api-key") {
        self.apiKey = apiKey
    }

    func setAPIKey(_ key: String?) {
        apiKey = key
    }

    func currentAPIKey() async -> String? {
        apiKey
    }
}

final class MockClock: ClockProviding, @unchecked Sendable {
    private var currentDate: Date
    private var currentMonotonic: TimeInterval

    init(date: Date = Date(timeIntervalSince1970: 1_700_000_000), monotonic: TimeInterval = 100.0) {
        self.currentDate = date
        self.currentMonotonic = monotonic
    }

    func advance(by seconds: TimeInterval) {
        currentDate = currentDate.addingTimeInterval(seconds)
        currentMonotonic += seconds
    }

    func now() -> Date {
        currentDate
    }

    func monotonicTime() -> TimeInterval {
        currentMonotonic
    }
}

actor MockTranscriptionProvider: TranscriptionProvider {
    let providerId = "mock-gemini"
    private(set) var callCount = 0
    private(set) var receivedRequests: [TranscriptionRequest] = []
    var handler: @Sendable (TranscriptionRequest) async throws -> TranscriptionResult

    init(
        handler: @escaping @Sendable (TranscriptionRequest) async throws -> TranscriptionResult
    ) {
        self.handler = handler
    }

    func setHandler(
        _ newHandler: @escaping @Sendable (TranscriptionRequest) async throws -> TranscriptionResult
    ) {
        handler = newHandler
    }

    func transcribe(_ request: TranscriptionRequest) async throws -> TranscriptionResult {
        callCount += 1
        receivedRequests.append(request)
        return try await handler(request)
    }
}
