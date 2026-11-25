import FlowmingoCore
import Foundation
import XCTest

final class ProactiveRetryPolicyTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    func testBackoffScheduleFollows2_5_15_30_60AndCapsAt60() {
        let policy = ProactiveRetryPolicy()

        XCTAssertEqual(policy.delay(forRetryCount: 0), 2)
        XCTAssertEqual(policy.delay(forRetryCount: 1), 5)
        XCTAssertEqual(policy.delay(forRetryCount: 2), 15)
        XCTAssertEqual(policy.delay(forRetryCount: 3), 30)
        XCTAssertEqual(policy.delay(forRetryCount: 4), 60)
        XCTAssertEqual(policy.delay(forRetryCount: 5), 60)
        XCTAssertEqual(policy.delay(forRetryCount: 20), 60)
    }

    func testErrorClassificationSeparatesRetryableAndActionRequired() {
        let policy = ProactiveRetryPolicy()
        let now = Date(timeIntervalSince1970: 1_700_000_000)

        let retryableKinds: [TranscriptionErrorKind] = [
            .networkOffline, .timeout, .rateLimited, .serverError, .invalidResponse, .unknown
        ]
        for kind in retryableKinds {
            XCTAssertTrue(policy.isRetryable(kind), "Expected \(kind) to be retryable")
            let decision = policy.decide(errorKind: kind, currentRetryCount: 1, now: now)
            XCTAssertEqual(decision.nextStatus, .retryingScheduled)
            XCTAssertEqual(decision.delaySeconds, 5)
            XCTAssertEqual(decision.nextRetryAt, now.addingTimeInterval(5))
        }

        let actionRequiredKinds: [TranscriptionErrorKind] = [
            .authInvalid, .quotaExceeded, .audioCorrupted
        ]
        for kind in actionRequiredKinds {
            XCTAssertFalse(policy.isRetryable(kind), "Expected \(kind) to require manual action")
            let decision = policy.decide(errorKind: kind, currentRetryCount: 0, now: now)
            XCTAssertEqual(decision.nextStatus, .failedActionRequired)
            XCTAssertNil(decision.delaySeconds)
            XCTAssertNil(decision.nextRetryAt)
        }
    }

    func testAutoRetryStopsAfterMaxAutoRetriesAttempts() {
        let policy = ProactiveRetryPolicy()
        let now = Date(timeIntervalSince1970: 1_700_000_000)

        let thirdAttempt = policy.decide(errorKind: .serverError, currentRetryCount: 2, now: now)
        XCTAssertEqual(thirdAttempt.nextStatus, .retryingScheduled)
        XCTAssertEqual(thirdAttempt.delaySeconds, 15)

        let cappedAttempt = policy.decide(errorKind: .serverError, currentRetryCount: 3, now: now)
        XCTAssertEqual(cappedAttempt.nextStatus, .failedActionRequired)
        XCTAssertNil(cappedAttempt.delaySeconds)
        XCTAssertNil(cappedAttempt.nextRetryAt)
    }

    func testNetworkOfflineToOnlineImmediatelyWakesAllRetryingScheduledRecords() async throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-retry-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("vault.sqlite"),
            recordingsDirectoryURL: root.appendingPathComponent("recordings", isDirectory: true)
        )

        let futureRetry = Date(timeIntervalSince1970: 1_700_050_000)
        let retrying1 = RecordingRecord(status: .retryingScheduled, nextRetryAt: futureRetry)
        let retrying2 = RecordingRecord(status: .retryingScheduled, nextRetryAt: futureRetry)
        let actionRequired = RecordingRecord(status: .failedActionRequired, errorKind: .authInvalid)
        let completed = RecordingRecord(status: .completed, polishedText: "done")

        try await vault.insertRecording(retrying1)
        try await vault.insertRecording(retrying2)
        try await vault.insertRecording(actionRequired)
        try await vault.insertRecording(completed)

        let collector = RecordedIDCollector()
        let scheduler = ProactiveRetryScheduler(
            initialConnectivity: .offline,
            vault: vault,
            onRetryRecord: { id in
                await collector.append(id)
            }
        )

        // Staying offline wakes nothing
        let stillOffline = await scheduler.updateConnectivity(.offline)
        XCTAssertTrue(stillOffline.isEmpty)

        // Transitioning offline -> online immediately wakes both retryingScheduled records even though nextRetryAt is in the future
        let woken = await scheduler.updateConnectivity(.online)
        XCTAssertEqual(Set(woken), Set([retrying1.id, retrying2.id]))
        let triggered = await collector.ids
        XCTAssertEqual(Set(triggered), Set([retrying1.id, retrying2.id]))

        // Staying online does not re-trigger
        let redundantOnline = await scheduler.updateConnectivity(.online)
        XCTAssertTrue(redundantOnline.isEmpty)
    }
}

private actor RecordedIDCollector {
    private(set) var ids: [UUID] = []

    func append(_ id: UUID) {
        ids.append(id)
    }
}
