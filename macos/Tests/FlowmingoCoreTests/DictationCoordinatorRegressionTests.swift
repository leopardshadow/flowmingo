import FlowmingoCore
import Foundation
import XCTest

private actor HUDStateRecorder {
    private(set) var states: [HUDState] = []

    func record(_ state: HUDState) {
        states.append(state)
    }
}

final class DictationCoordinatorRegressionTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private func makeVault() throws -> (SQLiteRecordingVault, URL) {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-reg-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("vault.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        return (vault, recordingsDir)
    }

    func testStartRecordingFailureResetsHotkeyMachineAndCleansEmptyDBRow() async throws {
        let (vault, _) = try makeVault()
        let capture = MockAudioCapture()
        await capture.setShouldFailStart(true)
        let provider = MockTranscriptionProvider { _ in
            TranscriptionResult(
                rawTranscript: "ok",
                polishedText: "OK。",
                detectedLanguages: ["en"],
                providerId: "mock",
                latencyMs: 50
            )
        }
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: capture,
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        do {
            try await coordinator.handleHotkey(.rightOptionDown(timestamp: 1.0))
            try await coordinator.handleHotkey(.rightOptionUp(timestamp: 1.1))
            XCTFail("Expected startRecording error to propagate")
        } catch {
            // Expected failure
        }

        let rowsAfterFailure = try await vault.fetchRecordings(status: nil, searchQuery: nil, limit: nil)
        XCTAssertTrue(rowsAfterFailure.isEmpty, "Empty .recording row must be cleaned up on start failure")
        let hudAfterFailure = await coordinator.hudState
        XCTAssertEqual(hudAfterFailure, .idle)

        // Next Right Option tap after microphone recovers must cleanly start recording (not get stuck!)
        await capture.setShouldFailStart(false)
        try await coordinator.handleHotkey(.rightOptionDown(timestamp: 2.0))
        try await coordinator.handleHotkey(.rightOptionUp(timestamp: 2.1))
        let activeId = await coordinator.activeRecordId
        XCTAssertNotNil(activeId)
    }

    private func seedRetryRecord(
        in vault: SQLiteRecordingVault,
        recordingsDir: URL,
        payload: String
    ) async throws -> UUID {
        let id = UUID()
        let data = Data(payload.utf8)
        let path = "\(id.uuidString).caf"
        try data.write(to: recordingsDir.appendingPathComponent(path))
        try await vault.insertRecording(RecordingRecord(
            id: id,
            status: .retryingScheduled,
            audioRelativePath: path,
            audioFormat: .caf,
            audioSizeBytes: Int64(data.count)
        ))
        return id
    }

    func testBackgroundRetryCompletionAndFailureNeverClobberActiveRecordingHUD() async throws {
        let (vault, recordingsDir) = try makeVault()
        let retryId1 = try await seedRetryRecord(in: vault, recordingsDir: recordingsDir, payload: "retry-audio-1")
        let retryId2 = try await seedRetryRecord(in: vault, recordingsDir: recordingsDir, payload: "retry-audio-2")

        let provider = MockTranscriptionProvider { request in
            if request.audioData == Data("retry-audio-2".utf8) {
                throw TranscriptionError(kind: .serverError, message: "503 unavailable")
            }
            return TranscriptionResult(
                rawTranscript: "補送完成",
                polishedText: "背景補送完成。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock",
                latencyMs: 100
            )
        }
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: MockAudioCapture(),
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        let activeRecord = try await coordinator.startRecording()
        let expectedHUD = HUDState.recording(
            recordId: activeRecord.id,
            micDeviceName: "MacBook Pro Microphone",
            silentWarning: false
        )

        let retriedOK = try await coordinator.retryRecording(id: retryId1)
        XCTAssertEqual(retriedOK.status, .completed)
        let hudAfterSuccess = await coordinator.hudState
        XCTAssertEqual(hudAfterSuccess, expectedHUD)

        let retriedFail = try await coordinator.retryRecording(id: retryId2)
        XCTAssertEqual(retriedFail.status, .retryingScheduled)
        let hudAfterFailure = await coordinator.hudState
        XCTAssertEqual(hudAfterFailure, expectedHUD)

        let events = await coordinator.deliveryEvents
        XCTAssertTrue(events.contains { event in
            if case .showDelayedNotification(let rec) = event {
                return rec.id == retryId1
            }
            return false
        })
    }

    func testFocusChangedDuringRecordingPastesIntoAppFocusedAtStopTime() async throws {
        let (vault, _) = try makeVault()
        let focus = MockFocusDetector(focus: FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Safari"))
        let inserter = MockTextInserter()
        let provider = MockTranscriptionProvider { _ in
            TranscriptionResult(
                rawTranscript: "貼到筆記",
                polishedText: "貼到 Notes。",
                detectedLanguages: ["zh-TW", "en"],
                providerId: "mock",
                latencyMs: 80
            )
        }
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: MockAudioCapture(),
                focusDetector: focus,
                textInserter: inserter,
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        _ = try await coordinator.startRecording()
        // User clicks into Notes while speaking, BEFORE stopping recording
        await focus.setFocus(FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"))

        let completed = try await coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(completed.targetAppBundleId, "com.apple.Notes")
        let pasted = await inserter.pastedTexts
        XCTAssertEqual(pasted, ["貼到 Notes。"])
    }

    func testIngestAudioLevelNotifiesOnHUDStateChangeWhenSilentWarningToggles() async throws {
        let (vault, _) = try makeVault()
        let recorder = HUDStateRecorder()
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: MockTranscriptionProvider { _ in
                    TranscriptionResult(
                        rawTranscript: "",
                        polishedText: "",
                        detectedLanguages: [],
                        providerId: "mock",
                        latencyMs: 10
                    )
                },
                audioCapture: MockAudioCapture(),
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            ),
            onHUDStateChange: { state in
                await recorder.record(state)
            }
        )

        let record = try await coordinator.startRecording()
        _ = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 0.0)
        _ = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 3.1)
        _ = await coordinator.ingestAudioLevel(samples: [0.25, -0.25], timestamp: 3.5)

        let states = await recorder.states
        XCTAssertEqual(
            states,
            [
                .recording(recordId: record.id, micDeviceName: "MacBook Pro Microphone", silentWarning: false),
                .recording(recordId: record.id, micDeviceName: "MacBook Pro Microphone", silentWarning: true),
                .recording(recordId: record.id, micDeviceName: "MacBook Pro Microphone", silentWarning: false)
            ]
        )
    }

    func testCompressesCAFToTempM4ABeforeUploadPreservesCAFOnFailureAndSwapsOnSuccess() async throws {
        let (vault, recordingsDir) = try makeVault()
        let compressor = MockAudioCompressor()
        let provider = MockTranscriptionProvider { _ in
            throw TranscriptionError(kind: .networkOffline, message: "offline")
        }
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: MockAudioCapture(),
                audioCompressor: compressor,
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        _ = try await coordinator.startRecording()
        let failed = try await coordinator.stopRecordingAndTranscribe()

        // Provider must have received compressed M4A (audio/mp4) BEFORE transcription completed
        let requests = await provider.receivedRequests
        XCTAssertEqual(requests.count, 1)
        XCTAssertEqual(requests.first?.audioFormat, .m4a)
        XCTAssertEqual(requests.first?.audioData, Data("mock-m4a-compressed".utf8))

        // On failure: original .caf must remain intact and .tmp.m4a must be cleaned up
        let cafPath = try XCTUnwrap(failed.audioRelativePath)
        XCTAssertEqual(failed.audioFormat, .caf)
        XCTAssertTrue(FileManager.default.fileExists(atPath: recordingsDir.appendingPathComponent(cafPath).path))
        let tempURL = recordingsDir.appendingPathComponent("\(failed.id.uuidString).tmp.m4a")
        XCTAssertFalse(FileManager.default.fileExists(atPath: tempURL.path))

        // Now provider succeeds on retry -> DB updated to .completed, .tmp.m4a promoted to .m4a, old .caf removed
        await provider.setHandler { _ in
            TranscriptionResult(
                rawTranscript: "壓縮後上傳成功",
                polishedText: "壓縮後上傳成功。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock",
                latencyMs: 90
            )
        }
        let completed = try await coordinator.retryRecording(id: failed.id)
        XCTAssertEqual(completed.status, .completed)
        XCTAssertEqual(completed.audioFormat, .m4a)
        XCTAssertEqual(completed.audioRelativePath, "\(failed.id.uuidString).m4a")
        XCTAssertFalse(FileManager.default.fileExists(atPath: recordingsDir.appendingPathComponent(cafPath).path))
        let finalM4A = recordingsDir.appendingPathComponent("\(failed.id.uuidString).m4a")
        XCTAssertTrue(FileManager.default.fileExists(atPath: finalM4A.path))
    }

    func testEscapeAtExactTwoSecondBoundarySavesCancelledAudio() async throws {
        let (vault, recordingsDir) = try makeVault()
        let capture = MockAudioCapture()
        await capture.setNextStopDuration(2.0)

        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: MockTranscriptionProvider { _ in
                    TranscriptionResult(
                        rawTranscript: "",
                        polishedText: "",
                        detectedLanguages: [],
                        providerId: "mock",
                        latencyMs: 10
                    )
                },
                audioCapture: capture,
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        let started = try await coordinator.startRecording()
        try await coordinator.cancelRecording()

        let fetched = try await vault.fetchRecording(id: started.id)
        XCTAssertEqual(fetched?.status, .cancelledSaved)
        let relPath = try XCTUnwrap(fetched?.audioRelativePath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: recordingsDir.appendingPathComponent(relPath).path))
    }

    func testResetSilentWatchdogGrantsFreshThreeSecondWindowAfterMicSwitch() async throws {
        let (vault, _) = try makeVault()
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: MockTranscriptionProvider { _ in
                    TranscriptionResult(
                        rawTranscript: "",
                        polishedText: "",
                        detectedLanguages: [],
                        providerId: "mock",
                        latencyMs: 10
                    )
                },
                audioCapture: MockAudioCapture(),
                focusDetector: MockFocusDetector(),
                textInserter: MockTextInserter(),
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        let record = try await coordinator.startRecording()
        _ = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 0.0)
        let warned = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 3.1)
        XCTAssertTrue(warned.isSilentWarningActive)

        await coordinator.resetSilentWatchdog(micDeviceName: "External USB Mic")
        let hudAfterSwitch = await coordinator.hudState
        XCTAssertEqual(
            hudAfterSwitch,
            .recording(recordId: record.id, micDeviceName: "External USB Mic", silentWarning: false)
        )

        // Fresh 3-second grace window starts from timestamp 4.0
        let atFour = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 4.0)
        XCTAssertFalse(atFour.isSilentWarningActive)
        let atSix = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 6.5)
        XCTAssertFalse(atSix.isSilentWarningActive)
        let atSevenPointOne = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 7.1)
        XCTAssertTrue(atSevenPointOne.isSilentWarningActive)
    }
}
