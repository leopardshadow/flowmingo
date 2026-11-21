import FlowmingoCore
import Foundation
import XCTest

final class DictationCoordinatorTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private struct Harness {
        let vault: SQLiteRecordingVault
        let recordingsDir: URL
        let capture: MockAudioCapture
        let compressor: MockAudioCompressor
        let focus: MockFocusDetector
        let inserter: MockTextInserter
        let apiKey: MockAPIKeyProvider
        let clock: MockClock
        let provider: MockTranscriptionProvider
        let coordinator: DictationCoordinator
    }

    private func makeHarness(
        focusContext: FocusContext = FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"),
        providerHandler: @escaping @Sendable (TranscriptionRequest) async throws -> TranscriptionResult = { _ in
            TranscriptionResult(
                rawTranscript: "呃測試使用 Swift 開發",
                polishedText: "測試使用 Swift 開發。",
                detectedLanguages: ["zh-TW", "en"],
                providerId: "mock-gemini",
                latencyMs: 320
            )
        }
    ) throws -> Harness {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-coord-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("flowmingo.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        let capture = MockAudioCapture()
        let compressor = MockAudioCompressor()
        let focus = MockFocusDetector(focus: focusContext)
        let inserter = MockTextInserter()
        let apiKey = MockAPIKeyProvider(apiKey: "valid-key")
        let clock = MockClock()
        let provider = MockTranscriptionProvider(handler: providerHandler)

        let dependencies = DictationCoordinatorDependencies(
            vault: vault,
            provider: provider,
            audioCapture: capture,
            audioCompressor: compressor,
            focusDetector: focus,
            textInserter: inserter,
            apiKeyProvider: apiKey,
            clock: clock
        )
        let coordinator = DictationCoordinator(dependencies: dependencies)

        return Harness(
            vault: vault,
            recordingsDir: recordingsDir,
            capture: capture,
            compressor: compressor,
            focus: focus,
            inserter: inserter,
            apiKey: apiKey,
            clock: clock,
            provider: provider,
            coordinator: coordinator
        )
    }

    func testHappyPathRightOptionToggleWriteAheadDBFirstAndPasteIntoFocusedInput() async throws {
        let harness = try makeHarness()

        try await harness.coordinator.handleHotkey(.rightOptionDown(timestamp: 1.0))
        try await harness.coordinator.handleHotkey(.rightOptionUp(timestamp: 1.15))

        let maybeActiveId = await harness.coordinator.activeRecordId
        let activeId = try XCTUnwrap(maybeActiveId)
        let inProgressRow = try await harness.vault.fetchRecording(id: activeId)
        XCTAssertEqual(inProgressRow?.status, .recording)
        XCTAssertNotNil(inProgressRow?.audioRelativePath)

        try await harness.coordinator.handleHotkey(.rightOptionDown(timestamp: 5.0))
        try await harness.coordinator.handleHotkey(.rightOptionUp(timestamp: 5.15))

        let savedRow = try await harness.vault.fetchRecording(id: activeId)
        XCTAssertEqual(savedRow?.status, .completed)
        XCTAssertEqual(savedRow?.polishedText, "測試使用 Swift 開發。")
        XCTAssertEqual(savedRow?.rawTranscript, "呃測試使用 Swift 開發")
        XCTAssertEqual(savedRow?.audioFormat, .m4a)

        let pasted = await harness.inserter.pastedTexts
        XCTAssertEqual(pasted, ["測試使用 Swift 開發。"])

        let events = await harness.coordinator.deliveryEvents
        XCTAssertTrue(events.contains { event in
            if case .pasted(let rec) = event {
                return rec.id == activeId
            }
            return false
        })
    }

    func testNoInputFieldFocusedDoesNotPasteAndEmitsShowCopyPopupAfterDBSave() async throws {
        let harness = try makeHarness(
            focusContext: FocusContext(isTextInputFocused: false, appBundleId: "com.apple.finder")
        )

        _ = try await harness.coordinator.startRecording()
        let completed = try await harness.coordinator.stopRecordingAndTranscribe()

        let dbRow = try await harness.vault.fetchRecording(id: completed.id)
        XCTAssertEqual(dbRow?.status, .completed)
        XCTAssertEqual(dbRow?.polishedText, "測試使用 Swift 開發。")

        let pasted = await harness.inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty, "Must NEVER blind-paste when cursor is not in a text input field")

        let events = await harness.coordinator.deliveryEvents
        XCTAssertTrue(events.contains { event in
            if case .showCopyPopup(let rec) = event {
                return rec.id == completed.id
            }
            return false
        })
    }

    func testEscapeUnderTwoSecondsDiscardsAudioFileAndDeletesDBRow() async throws {
        let harness = try makeHarness()
        await harness.capture.setNextStopDuration(1.4)

        try await harness.coordinator.handleHotkey(.rightOptionDown(timestamp: 1.0))
        try await harness.coordinator.handleHotkey(.rightOptionUp(timestamp: 1.1))
        let maybeRecordId = await harness.coordinator.activeRecordId
        let recordId = try XCTUnwrap(maybeRecordId)
        let fetchedBeforeCancel = try await harness.vault.fetchRecording(id: recordId)
        let rowBeforeCancel = try XCTUnwrap(fetchedBeforeCancel)
        let audioPath = try XCTUnwrap(rowBeforeCancel.audioRelativePath)
        let fullAudioURL = harness.recordingsDir.appendingPathComponent(audioPath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: fullAudioURL.path))

        try await harness.coordinator.handleHotkey(
            .keyDown(keyCode: HotkeyStateMachine.escapeKeyCode, timestamp: 2.5)
        )

        let hud = await harness.coordinator.hudState
        XCTAssertEqual(hud, .idle)
        XCTAssertFalse(FileManager.default.fileExists(atPath: fullAudioURL.path))
        let deletedRow = try await harness.vault.fetchRecording(id: recordId)
        XCTAssertNil(deletedRow)
        let events = await harness.coordinator.deliveryEvents
        XCTAssertTrue(events.contains(.cancelledDiscarded))
    }

    func testEscapeAtOrOverTwoSecondsSavesAsCancelledSavedAndSupportsLaterTranscription() async throws {
        let harness = try makeHarness()
        await harness.capture.setNextStopDuration(3.2)

        try await harness.coordinator.handleHotkey(.rightOptionDown(timestamp: 1.0))
        try await harness.coordinator.handleHotkey(.rightOptionUp(timestamp: 1.1))
        let maybeRecordId = await harness.coordinator.activeRecordId
        let recordId = try XCTUnwrap(maybeRecordId)

        try await harness.coordinator.handleHotkey(
            .keyDown(keyCode: HotkeyStateMachine.escapeKeyCode, timestamp: 4.3)
        )

        let fetchedCancelled = try await harness.vault.fetchRecording(id: recordId)
        let cancelledRow = try XCTUnwrap(fetchedCancelled)
        XCTAssertEqual(cancelledRow.status, .cancelledSaved)
        let relPath = try XCTUnwrap(cancelledRow.audioRelativePath)
        let savedURL = harness.recordingsDir.appendingPathComponent(relPath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: savedURL.path))

        let transcribed = try await harness.coordinator.transcribeCancelled(id: recordId)
        XCTAssertEqual(transcribed.status, .completed)
        XCTAssertEqual(transcribed.polishedText, "測試使用 Swift 開發。")

        let dbAfter = try await harness.vault.fetchRecording(id: recordId)
        XCTAssertEqual(dbAfter?.status, .completed)
    }

    func testNetworkFailureSchedulesRetryPreservesAudioAndRestoresWithoutPaste() async throws {
        let harness = try makeHarness { _ in
            throw TranscriptionError(kind: .networkOffline, message: "No internet connection")
        }

        _ = try await harness.coordinator.startRecording()
        let failed = try await harness.coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(failed.status, .retryingScheduled)
        XCTAssertEqual(failed.errorKind, .networkOffline)
        XCTAssertEqual(failed.retryCount, 1)
        XCTAssertNotNil(failed.nextRetryAt)

        let audioPath = try XCTUnwrap(failed.audioRelativePath)
        let audioURL = harness.recordingsDir.appendingPathComponent(audioPath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: audioURL.path))

        let hud = await harness.coordinator.hudState
        if case .retrying(let hudRecordId, let errorKind, _, _) = hud {
            XCTAssertEqual(hudRecordId, failed.id)
            XCTAssertEqual(errorKind, .networkOffline)
        } else {
            XCTFail("Expected HUD retrying state, got \(hud)")
        }

        // Go offline then restore network with working provider
        _ = await harness.coordinator.handleConnectivityChange(.offline)
        await harness.provider.setHandler { _ in
            TranscriptionResult(
                rawTranscript: "斷網恢復補轉錄",
                polishedText: "斷網恢復後自動補轉錄成功。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock-gemini",
                latencyMs: 280
            )
        }

        let retriedRecords = await harness.coordinator.handleConnectivityChange(.online)
        XCTAssertEqual(retriedRecords.count, 1)
        XCTAssertEqual(retriedRecords.first?.status, .completed)
        XCTAssertEqual(retriedRecords.first?.polishedText, "斷網恢復後自動補轉錄成功。")

        // Delayed retry must NEVER call paste
        let pasted = await harness.inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty, "Delayed background retry must NEVER auto-paste")

        let events = await harness.coordinator.deliveryEvents
        XCTAssertTrue(events.contains { event in
            if case .showDelayedNotification(let rec) = event {
                return rec.id == failed.id && rec.status == .completed
            }
            return false
        })
    }

    func testAuthFailureMarksFailedActionRequiredPreservesAudioAndSucceedsAfterKeyFix() async throws {
        let harness = try makeHarness { request in
            if request.apiKey == "expired-key" {
                throw TranscriptionError(kind: .authInvalid, message: "HTTP 401 Unauthorized", httpStatusCode: 401)
            }
            return TranscriptionResult(
                rawTranscript: "更新金鑰後成功",
                polishedText: "更新 API Key 後轉錄成功。",
                detectedLanguages: ["zh-TW", "en"],
                providerId: "mock-gemini",
                latencyMs: 210
            )
        }
        await harness.apiKey.setAPIKey("expired-key")

        _ = try await harness.coordinator.startRecording()
        let failed = try await harness.coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(failed.status, .failedActionRequired)
        XCTAssertEqual(failed.errorKind, .authInvalid)
        XCTAssertNil(failed.nextRetryAt)

        let audioPath = try XCTUnwrap(failed.audioRelativePath)
        let audioURL = harness.recordingsDir.appendingPathComponent(audioPath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: audioURL.path))

        // Network reconnect must NOT auto-retry failedActionRequired
        _ = await harness.coordinator.handleConnectivityChange(.offline)
        let autoRetried = await harness.coordinator.handleConnectivityChange(.online)
        XCTAssertTrue(autoRetried.isEmpty)

        // Fix API key and manually retry
        await harness.apiKey.setAPIKey("fixed-valid-key")
        let recovered = try await harness.coordinator.retryRecording(id: failed.id)
        XCTAssertEqual(recovered.status, .completed)
        XCTAssertEqual(recovered.polishedText, "更新 API Key 後轉錄成功。")

        let pasted = await harness.inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty, "Manual retry must not blindly paste")
    }

    func testHandleNetworkBecameReachableImmediatelyRetriesPendingRecordings() async throws {
        let harness = try makeHarness { _ in
            throw TranscriptionError(kind: .timeout, message: "Request timed out")
        }

        _ = try await harness.coordinator.startRecording()
        let failed = try await harness.coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(failed.status, .retryingScheduled)

        await harness.provider.setHandler { _ in
            TranscriptionResult(
                rawTranscript: "網路恢復補送",
                polishedText: "網路恢復後已補送完成。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock-gemini",
                latencyMs: 180
            )
        }

        let recovered = await harness.coordinator.handleNetworkBecameReachable()
        XCTAssertEqual(recovered.count, 1)
        XCTAssertEqual(recovered.first?.id, failed.id)
        XCTAssertEqual(recovered.first?.status, .completed)
        let pasted = await harness.inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty)
    }

    func testProcessDueRetriesOnlyExecutesRecordsWhoseNextRetryAtHasElapsed() async throws {
        let harness = try makeHarness { _ in
            throw TranscriptionError(kind: .serverError, message: "HTTP 503", httpStatusCode: 503)
        }

        _ = try await harness.coordinator.startRecording()
        let failed = try await harness.coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(failed.status, .retryingScheduled)

        await harness.provider.setHandler { _ in
            TranscriptionResult(
                rawTranscript: "定時重試成功",
                polishedText: "定時重試成功。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock-gemini",
                latencyMs: 190
            )
        }

        // Before 2-second backoff elapses, nothing should retry.
        harness.clock.advance(by: 1.0)
        let tooEarly = await harness.coordinator.processDueRetries()
        XCTAssertTrue(tooEarly.isEmpty)

        // After 2-second backoff elapses, the record becomes due and completes.
        harness.clock.advance(by: 1.5)
        let dueResults = await harness.coordinator.processDueRetries()
        XCTAssertEqual(dueResults.count, 1)
        XCTAssertEqual(dueResults.first?.id, failed.id)
        XCTAssertEqual(dueResults.first?.status, .completed)
    }
}
