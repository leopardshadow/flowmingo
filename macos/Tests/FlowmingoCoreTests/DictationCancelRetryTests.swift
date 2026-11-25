import FlowmingoCore
import Foundation
import XCTest

final class DictationCancelRetryTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private func makeVault() throws -> SQLiteRecordingVault {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-cancel-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        return try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("vault.sqlite"),
            recordingsDirectoryURL: root.appendingPathComponent("recordings", isDirectory: true)
        )
    }

    private func makeCoordinator(
        vault: SQLiteRecordingVault,
        provider: TranscriptionProvider,
        clock: ClockProviding = MockClock(),
        inserter: TextInserting = MockTextInserter()
    ) -> DictationCoordinator {
        DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: MockAudioCapture(),
                focusDetector: MockFocusDetector(),
                textInserter: inserter,
                apiKeyProvider: MockAPIKeyProvider(),
                clock: clock,
                retryPolicy: ProactiveRetryPolicy()
            )
        )
    }

    func testCancelDuringInFlightTranscriptionStopsRequestPreservesAudioAndNeverPastes() async throws {
        let vault = try makeVault()
        let inserter = MockTextInserter()
        let provider = MockTranscriptionProvider { _ in
            try await Task.sleep(nanoseconds: 10_000_000_000)
            return TranscriptionResult(
                rawTranscript: "不該貼上",
                polishedText: "不該貼上。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock",
                latencyMs: 100
            )
        }
        let coordinator = makeCoordinator(vault: vault, provider: provider, inserter: inserter)

        let started = try await coordinator.startRecording()
        let stopTask = Task {
            try await coordinator.stopRecordingAndTranscribe()
        }

        for _ in 0..<50 {
            if case .transcribing(let activeId) = await coordinator.hudState, activeId == started.id {
                break
            }
            try await Task.sleep(nanoseconds: 10_000_000)
        }

        let cancelled = try await coordinator.cancelTranscriptionOrRetry(id: started.id)
        XCTAssertEqual(cancelled?.status, .cancelledSaved)
        XCTAssertNil(cancelled?.nextRetryAt)

        let finished = try await stopTask.value
        XCTAssertEqual(finished.status, .cancelledSaved)
        let hud = await coordinator.hudState
        XCTAssertEqual(hud, .idle)
        let pasted = await inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty)

        let stored = try await vault.fetchRecording(id: started.id)
        XCTAssertEqual(stored?.status, .cancelledSaved)
        XCTAssertNotNil(stored?.audioRelativePath)
    }

    func testStopAllPendingRetriesStopsMultipleScheduledRecordsAndPreventsFutureRetries() async throws {
        let vault = try makeVault()
        let clock = MockClock()
        let provider = MockTranscriptionProvider { _ in
            throw TranscriptionError(kind: .serverError, message: "503 unavailable", httpStatusCode: 503)
        }
        let coordinator = makeCoordinator(vault: vault, provider: provider, clock: clock)

        _ = try await coordinator.startRecording()
        let first = try await coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(first.status, .retryingScheduled)

        _ = try await coordinator.startRecording()
        let second = try await coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(second.status, .retryingScheduled)

        let stoppedCount = try await coordinator.stopAllPendingRetries()
        XCTAssertEqual(stoppedCount, 2)
        let hud = await coordinator.hudState
        XCTAssertEqual(hud, .idle)

        clock.advance(by: 120)
        let dueAfterStop = await coordinator.processDueRetries()
        XCTAssertTrue(dueAfterStop.isEmpty)

        let storedFirst = try await vault.fetchRecording(id: first.id)
        let storedSecond = try await vault.fetchRecording(id: second.id)
        XCTAssertEqual(storedFirst?.status, .cancelledSaved)
        XCTAssertEqual(storedSecond?.status, .cancelledSaved)
    }

    func testAutoRetryStopsAfterThreeRetriesAndManualRetryResetsBudget() async throws {
        let vault = try makeVault()
        let clock = MockClock()
        let provider = MockTranscriptionProvider { _ in
            throw TranscriptionError(kind: .serverError, message: "503", httpStatusCode: 503)
        }
        let coordinator = makeCoordinator(vault: vault, provider: provider, clock: clock)

        _ = try await coordinator.startRecording()
        let initial = try await coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(initial.status, .retryingScheduled)
        XCTAssertEqual(initial.retryCount, 1)

        for (step, expectedCount) in [(10.0, 2), (20.0, 3)] {
            clock.advance(by: step)
            _ = await coordinator.processDueRetries()
            let updated = try await vault.fetchRecording(id: initial.id)
            XCTAssertEqual(updated?.status, .retryingScheduled)
            XCTAssertEqual(updated?.retryCount, expectedCount)
        }

        clock.advance(by: 60)
        _ = await coordinator.processDueRetries()
        let afterCap = try await vault.fetchRecording(id: initial.id)
        XCTAssertEqual(afterCap?.status, .failedActionRequired)
        XCTAssertNil(afterCap?.nextRetryAt)

        clock.advance(by: 600)
        let noMoreAuto = await coordinator.processDueRetries()
        XCTAssertTrue(noMoreAuto.isEmpty)

        await provider.setHandler { _ in
            TranscriptionResult(
                rawTranscript: "手動補轉成功",
                polishedText: "手動補轉成功。",
                detectedLanguages: ["zh-TW"],
                providerId: "mock",
                latencyMs: 50
            )
        }
        let recovered = try await coordinator.retryRecording(id: initial.id)
        XCTAssertEqual(recovered.status, .completed)
        XCTAssertEqual(recovered.polishedText, "手動補轉成功。")
    }
}
