import FlowmingoCore
import Foundation
import XCTest

final class DictationCoordinatorFaultTests: XCTestCase {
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
            .appendingPathComponent("flowmingo-fault-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("vault.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        return (vault, recordingsDir)
    }

    func testCompressionFailureKeepsOriginalCAFAndCompletedTranscriptIntact() async throws {
        let (vault, recordingsDir) = try makeVault()
        let compressor = MockAudioCompressor()
        await compressor.setShouldFail(true)
        let capture = MockAudioCapture()
        let inserter = MockTextInserter()
        let focus = MockFocusDetector(focus: FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"))
        let provider = MockTranscriptionProvider { _ in
            TranscriptionResult(
                rawTranscript: "原始文字",
                polishedText: "潤飾文字。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock-gemini",
                latencyMs: 120
            )
        }

        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: capture,
                audioCompressor: compressor,
                focusDetector: focus,
                textInserter: inserter,
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        _ = try await coordinator.startRecording()
        let completed = try await coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(completed.status, .completed)
        XCTAssertEqual(completed.audioFormat, .caf)
        XCTAssertEqual(completed.polishedText, "潤飾文字。")
        let relPath = try XCTUnwrap(completed.audioRelativePath)
        XCTAssertTrue(FileManager.default.fileExists(atPath: recordingsDir.appendingPathComponent(relPath).path))
    }

    func testFocusSwitchDuringTranscriptionEmitsDelayedNotificationInsteadOfBlindPaste() async throws {
        let (vault, _) = try makeVault()
        let capture = MockAudioCapture()
        let inserter = MockTextInserter()
        let focus = MockFocusDetector(focus: FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"))
        let provider = MockTranscriptionProvider { _ in
            await focus.setFocus(FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Terminal"))
            return TranscriptionResult(
                rawTranscript: "切換視窗測試",
                polishedText: "切換視窗後不應亂貼。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock-gemini",
                latencyMs: 150
            )
        }

        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: capture,
                focusDetector: focus,
                textInserter: inserter,
                apiKeyProvider: MockAPIKeyProvider()
            )
        )

        _ = try await coordinator.startRecording()
        let completed = try await coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(completed.status, .completed)
        let pasted = await inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty, "Must not paste into a different foreground app")

        let events = await coordinator.deliveryEvents
        XCTAssertTrue(events.contains { event in
            if case .showDelayedNotification(let rec) = event {
                return rec.id == completed.id
            }
            return false
        })
    }

    func testZeroByteAudioOnStopMarksFailedActionRequiredAudioCorrupted() async throws {
        let (vault, _) = try makeVault()
        let capture = MockAudioCapture()
        await capture.setBytesToWrite(Data())
        let provider = MockTranscriptionProvider { _ in
            XCTFail("Provider must not be called for 0-byte audio")
            throw TranscriptionError(kind: .unknown, message: "unexpected")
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

        _ = try await coordinator.startRecording()
        let result = try await coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(result.status, .failedActionRequired)
        XCTAssertEqual(result.errorKind, .audioCorrupted)
        let providerCalls = await provider.callCount
        XCTAssertEqual(providerCalls, 0)
    }

    func testSilentMicWatchdogUpdatesHUDWarningStateAndClearsOnSpeech() async throws {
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
        _ = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 10.0)
        _ = await coordinator.ingestAudioLevel(samples: [0.0, 0.0], timestamp: 13.1)

        let warnedHUD = await coordinator.hudState
        XCTAssertEqual(
            warnedHUD,
            .recording(recordId: record.id, micDeviceName: "MacBook Pro Microphone", silentWarning: true)
        )

        _ = await coordinator.ingestAudioLevel(samples: [0.25, -0.25], timestamp: 13.5)
        let recoveredHUD = await coordinator.hudState
        XCTAssertEqual(
            recoveredHUD,
            .recording(recordId: record.id, micDeviceName: "MacBook Pro Microphone", silentWarning: false)
        )
    }
}

private extension MockAudioCompressor {
    func setShouldFail(_ value: Bool) {
        shouldFail = value
    }
}
