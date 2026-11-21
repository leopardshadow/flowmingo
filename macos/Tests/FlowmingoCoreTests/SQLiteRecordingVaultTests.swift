import FlowmingoCore
import Foundation
import XCTest

final class SQLiteRecordingVaultTests: XCTestCase {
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
            .appendingPathComponent("flowmingo-vault-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let dbURL = root.appendingPathComponent("flowmingo.sqlite")
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(databaseURL: dbURL, recordingsDirectoryURL: recordingsDir)
        return (vault, recordingsDir)
    }

    func testPragmaEnablesWALModeAndSynchronousFull() async throws {
        let (vault, _) = try makeVault()
        let pragma = try await vault.pragmaInfo()

        XCTAssertEqual(pragma.journalMode.lowercased(), "wal")
        XCTAssertEqual(pragma.synchronous, 2)
    }

    func testRecordingCRUDStatusFilterAndSearch() async throws {
        let (vault, _) = try makeVault()
        let baseDate = Date(timeIntervalSince1970: 1_700_000_000)

        let first = RecordingRecord(
            id: UUID(),
            createdAt: baseDate,
            updatedAt: baseDate,
            status: .completed,
            audioRelativePath: "first.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 2048,
            durationSeconds: 4.5,
            rawTranscript: "呃我想要用 Swift 開發一個工具",
            polishedText: "我想要使用 Swift 開發一個工具。",
            detectedLanguages: ["zh-TW", "en"],
            micDeviceName: "MacBook Pro Microphone",
            targetAppBundleId: "com.apple.Notes",
            providerId: "gemini-flash",
            latencyMs: 650
        )

        let second = RecordingRecord(
            id: UUID(),
            createdAt: baseDate.addingTimeInterval(60),
            updatedAt: baseDate.addingTimeInterval(60),
            status: .retryingScheduled,
            audioRelativePath: "second.caf",
            audioFormat: .caf,
            audioSizeBytes: 8192,
            durationSeconds: 7.2,
            rawTranscript: "測試 Gemini API 重試機制",
            polishedText: nil,
            errorKind: .networkOffline,
            errorMessage: "Offline",
            retryCount: 1,
            nextRetryAt: baseDate.addingTimeInterval(62)
        )

        try await vault.insertRecording(first)
        try await vault.insertRecording(second)

        let fetched = try await vault.fetchRecording(id: first.id)
        XCTAssertEqual(fetched?.polishedText, first.polishedText)
        XCTAssertEqual(fetched?.detectedLanguages, ["zh-TW", "en"])
        XCTAssertEqual(fetched?.latencyMs, 650)

        let all = try await vault.fetchRecordings(status: nil, searchQuery: nil, limit: nil)
        XCTAssertEqual(all.map(\.id), [second.id, first.id])

        let retrying = try await vault.fetchRecordings(status: .retryingScheduled, searchQuery: nil, limit: nil)
        XCTAssertEqual(retrying.map(\.id), [second.id])

        let searchPolished = try await vault.fetchRecordings(status: nil, searchQuery: "Swift", limit: nil)
        XCTAssertEqual(searchPolished.map(\.id), [first.id])

        let searchRaw = try await vault.fetchRecordings(status: nil, searchQuery: "Gemini", limit: nil)
        XCTAssertEqual(searchRaw.map(\.id), [second.id])
    }

    func testDictionaryCRUDAndEnabledFilter() async throws {
        let (vault, _) = try makeVault()

        var entry1 = DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥"], note: "App name", enabled: true)
        let entry2 = DictionaryEntry(term: "WhisperKit", hints: ["微斯帕"], note: nil, enabled: false)

        try await vault.upsertDictionaryEntry(entry1)
        try await vault.upsertDictionaryEntry(entry2)

        let all = try await vault.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertEqual(all.count, 2)

        let enabledOnly = try await vault.fetchDictionaryEntries(enabledOnly: true)
        XCTAssertEqual(enabledOnly.map(\.term), ["Flowmingo"])

        entry1.hints.append("flow mingo")
        entry1.updatedAt = Date(timeIntervalSince1970: 1_700_000_500)
        try await vault.upsertDictionaryEntry(entry1)

        let updated = try await vault.fetchDictionaryEntry(id: entry1.id)
        XCTAssertEqual(updated?.hints, ["佛羅明哥", "flow mingo"])

        try await vault.deleteDictionaryEntry(id: entry2.id)
        let remaining = try await vault.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertEqual(remaining.map(\.id), [entry1.id])
    }

    func testExplicitDeletionModesDeleteRecordAndAudioVsAudioOnly() async throws {
        let (vault, recordingsDir) = try makeVault()

        let fileA = recordingsDir.appendingPathComponent("a.m4a")
        let fileB = recordingsDir.appendingPathComponent("b.m4a")
        try Data("audio-a".utf8).write(to: fileA)
        try Data("audio-b".utf8).write(to: fileB)

        let recA = RecordingRecord(
            status: .completed,
            audioRelativePath: "a.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 7,
            rawTranscript: "raw A",
            polishedText: "polished A"
        )
        let recB = RecordingRecord(
            status: .completed,
            audioRelativePath: "b.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 7,
            rawTranscript: "raw B",
            polishedText: "polished B"
        )

        try await vault.insertRecording(recA)
        try await vault.insertRecording(recB)

        try await vault.deleteRecording(id: recA.id, mode: .deleteRecordAndAudio)
        XCTAssertFalse(FileManager.default.fileExists(atPath: fileA.path))
        let deletedRow = try await vault.fetchRecording(id: recA.id)
        XCTAssertNil(deletedRow)

        try await vault.deleteRecording(id: recB.id, mode: .deleteAudioOnly)
        XCTAssertFalse(FileManager.default.fileExists(atPath: fileB.path))
        let keptRow = try await vault.fetchRecording(id: recB.id)
        XCTAssertNotNil(keptRow)
        XCTAssertNil(keptRow?.audioRelativePath)
        XCTAssertNil(keptRow?.audioFormat)
        XCTAssertEqual(keptRow?.audioSizeBytes, 0)
        XCTAssertEqual(keptRow?.polishedText, "polished B")
        XCTAssertEqual(keptRow?.rawTranscript, "raw B")
    }

    func testSafeAudioSwapKeepsOldCAFWhenReplacementMissingOrEmptyAndSwapsWhenValid() async throws {
        let (vault, recordingsDir) = try makeVault()
        let oldCAF = recordingsDir.appendingPathComponent("clip.caf")
        try Data("original-pcm-caf-bytes".utf8).write(to: oldCAF)

        let record = RecordingRecord(
            status: .completed,
            audioRelativePath: "clip.caf",
            audioFormat: .caf,
            audioSizeBytes: 22
        )
        try await vault.insertRecording(record)

        // Missing replacement must fail and keep old CAF intact
        do {
            _ = try await vault.swapAudioFile(recordingId: record.id, newRelativePath: "missing.m4a", newFormat: .m4a)
            XCTFail("Expected invalidAudioReplacement when replacement file is missing")
        } catch let error as VaultError {
            if case .invalidAudioReplacement = error {
                // expected
            } else {
                XCTFail("Unexpected VaultError: \(error)")
            }
        }
        XCTAssertTrue(FileManager.default.fileExists(atPath: oldCAF.path))

        // Empty 0-byte replacement must fail and keep old CAF intact
        let emptyM4A = recordingsDir.appendingPathComponent("empty.m4a")
        try Data().write(to: emptyM4A)
        do {
            _ = try await vault.swapAudioFile(recordingId: record.id, newRelativePath: "empty.m4a", newFormat: .m4a)
            XCTFail("Expected invalidAudioReplacement when replacement file is 0 bytes")
        } catch let error as VaultError {
            if case .invalidAudioReplacement = error {
                // expected
            } else {
                XCTFail("Unexpected VaultError: \(error)")
            }
        }
        XCTAssertTrue(FileManager.default.fileExists(atPath: oldCAF.path))

        // Valid >0-byte replacement updates DB and removes old CAF
        let validM4A = recordingsDir.appendingPathComponent("clip.m4a")
        try Data("compressed-m4a-data".utf8).write(to: validM4A)
        let swapped = try await vault.swapAudioFile(
            recordingId: record.id,
            newRelativePath: "clip.m4a",
            newFormat: .m4a
        )

        XCTAssertEqual(swapped.audioRelativePath, "clip.m4a")
        XCTAssertEqual(swapped.audioFormat, .m4a)
        XCTAssertEqual(swapped.audioSizeBytes, 19)
        XCTAssertFalse(FileManager.default.fileExists(atPath: oldCAF.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: validM4A.path))
    }

    func testCrashRecoveryRescuesStuckRowsMarksZeroByteCorruptedAndDiscoversOrphanFiles() async throws {
        let (vault, recordingsDir) = try makeVault()
        let recoveryNow = Date(timeIntervalSince1970: 1_700_010_000)

        // 1. Stuck `recording` with valid audio -> rescued to `retryingScheduled`
        let stuckRecordingFile = recordingsDir.appendingPathComponent("stuck-rec.caf")
        try Data("valid-audio-1".utf8).write(to: stuckRecordingFile)
        let stuckRecording = RecordingRecord(
            status: .recording,
            audioRelativePath: "stuck-rec.caf",
            audioFormat: .caf,
            audioSizeBytes: 0
        )
        try await vault.insertRecording(stuckRecording)

        // 2. Stuck `transcribing` with valid audio -> rescued to `retryingScheduled`
        let stuckTranscribingFile = recordingsDir.appendingPathComponent("stuck-trans.caf")
        try Data("valid-audio-2".utf8).write(to: stuckTranscribingFile)
        let stuckTranscribing = RecordingRecord(
            status: .transcribing,
            audioRelativePath: "stuck-trans.caf",
            audioFormat: .caf,
            audioSizeBytes: 13
        )
        try await vault.insertRecording(stuckTranscribing)

        // 3. Stuck `recording` with 0-byte audio -> marked `failedActionRequired` (.audioCorrupted)
        let emptyFile = recordingsDir.appendingPathComponent("zero.caf")
        try Data().write(to: emptyFile)
        let corruptedRecord = RecordingRecord(
            status: .recording,
            audioRelativePath: "zero.caf",
            audioFormat: .caf,
            audioSizeBytes: 0
        )
        try await vault.insertRecording(corruptedRecord)

        // 4. Orphan .caf and .m4a files on disk not registered in DB -> discovered as `retryingScheduled`
        let orphanCAF = recordingsDir.appendingPathComponent("orphan-1.caf")
        let orphanM4A = recordingsDir.appendingPathComponent("orphan-2.m4a")
        try Data("orphan-caf-bytes".utf8).write(to: orphanCAF)
        try Data("orphan-m4a-bytes".utf8).write(to: orphanM4A)

        // 5. Completed record must remain untouched
        let completedFile = recordingsDir.appendingPathComponent("done.m4a")
        try Data("done-audio".utf8).write(to: completedFile)
        let completed = RecordingRecord(
            status: .completed,
            audioRelativePath: "done.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 10,
            polishedText: "已經完成。"
        )
        try await vault.insertRecording(completed)

        let report = try await vault.performCrashRecovery(now: recoveryNow)

        XCTAssertEqual(Set(report.rescuedRecordingIds), Set([stuckRecording.id, stuckTranscribing.id]))
        XCTAssertEqual(report.corruptedRecordingIds, [corruptedRecord.id])
        XCTAssertEqual(report.orphanRecordingIds.count, 2)

        let rescued1 = try await vault.fetchRecording(id: stuckRecording.id)
        XCTAssertEqual(rescued1?.status, .retryingScheduled)
        XCTAssertEqual(rescued1?.audioSizeBytes, 13)

        let rescued2 = try await vault.fetchRecording(id: stuckTranscribing.id)
        XCTAssertEqual(rescued2?.status, .retryingScheduled)

        let failedCorrupted = try await vault.fetchRecording(id: corruptedRecord.id)
        XCTAssertEqual(failedCorrupted?.status, .failedActionRequired)
        XCTAssertEqual(failedCorrupted?.errorKind, .audioCorrupted)

        let allRetryable = try await vault.fetchRetryableRecordings()
        XCTAssertEqual(allRetryable.count, 4)

        let stillCompleted = try await vault.fetchRecording(id: completed.id)
        XCTAssertEqual(stillCompleted?.status, .completed)
    }

    func testCrashRecoveryRescuesRecordedPendingIgnoresTmpAndAvoidsDuplicateOrphan() async throws {
        let (vault, recordingsDir) = try makeVault()
        let now = Date(timeIntervalSince1970: 1_700_020_000)

        // 1. Stuck `recordedPending` with valid audio -> must be rescued to `retryingScheduled`
        let pendingId = UUID()
        let pendingCAF = recordingsDir.appendingPathComponent("\(pendingId.uuidString).caf")
        try Data("pending-audio-bytes".utf8).write(to: pendingCAF)
        let pendingRecord = RecordingRecord(
            id: pendingId,
            status: .recordedPending,
            audioRelativePath: "\(pendingId.uuidString).caf",
            audioFormat: .caf,
            audioSizeBytes: 19
        )
        try await vault.insertRecording(pendingRecord)

        // 2. Temporary `.tmp.m4a` and `.m4a.tmp` files must NEVER be adopted as orphans
        try Data("temp-compress-1".utf8).write(
            to: recordingsDir.appendingPathComponent("\(pendingId.uuidString).tmp.m4a")
        )
        try Data("temp-compress-2".utf8).write(
            to: recordingsDir.appendingPathComponent("\(UUID().uuidString).m4a.tmp")
        )

        // 3. Promoted `<existingId>.m4a` on disk while DB still points to `<existingId>.caf`
        // must NOT create a duplicate orphan record
        let existingId = UUID()
        try Data("existing-caf".utf8).write(
            to: recordingsDir.appendingPathComponent("\(existingId.uuidString).caf")
        )
        try Data("existing-m4a".utf8).write(
            to: recordingsDir.appendingPathComponent("\(existingId.uuidString).m4a")
        )
        let existingRecord = RecordingRecord(
            id: existingId,
            status: .completed,
            audioRelativePath: "\(existingId.uuidString).caf",
            audioFormat: .caf,
            audioSizeBytes: 12,
            polishedText: "已完成。"
        )
        try await vault.insertRecording(existingRecord)

        let report = try await vault.performCrashRecovery(now: now)

        XCTAssertEqual(report.rescuedRecordingIds, [pendingId])
        XCTAssertTrue(report.corruptedRecordingIds.isEmpty)
        XCTAssertTrue(report.orphanRecordingIds.isEmpty)

        let rescued = try await vault.fetchRecording(id: pendingId)
        XCTAssertEqual(rescued?.status, .retryingScheduled)
    }

    func testBatchDeleteAudioOnlyAndBatchDeleteRecordings() async throws {
        let (vault, recordingsDir) = try makeVault()

        let file1 = recordingsDir.appendingPathComponent("batch1.m4a")
        let file2 = recordingsDir.appendingPathComponent("batch2.m4a")
        let file3 = recordingsDir.appendingPathComponent("batch3.m4a")
        try Data("one".utf8).write(to: file1)
        try Data("two".utf8).write(to: file2)
        try Data("three".utf8).write(to: file3)

        let rec1 = RecordingRecord(
            status: .completed,
            audioRelativePath: "batch1.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 3,
            polishedText: "第一筆"
        )
        let rec2 = RecordingRecord(
            status: .completed,
            audioRelativePath: "batch2.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 3,
            polishedText: "第二筆"
        )
        let rec3 = RecordingRecord(
            status: .completed,
            audioRelativePath: "batch3.m4a",
            audioFormat: .m4a,
            audioSizeBytes: 5,
            polishedText: "第三筆"
        )
        try await vault.insertRecording(rec1)
        try await vault.insertRecording(rec2)
        try await vault.insertRecording(rec3)

        let audioDeleted = try await vault.batchDeleteAudioOnly(ids: [rec1.id, rec2.id, UUID()])
        XCTAssertEqual(audioDeleted, 2)
        XCTAssertFalse(FileManager.default.fileExists(atPath: file1.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: file2.path))
        let row1 = try await vault.fetchRecording(id: rec1.id)
        XCTAssertNil(row1?.audioRelativePath)
        XCTAssertEqual(row1?.polishedText, "第一筆")

        let recordsDeleted = try await vault.batchDeleteRecordings(ids: [rec2.id, rec3.id])
        XCTAssertEqual(recordsDeleted, 2)
        XCTAssertFalse(FileManager.default.fileExists(atPath: file3.path))
        let remaining = try await vault.fetchRecordings(status: nil, searchQuery: nil, limit: nil)
        XCTAssertEqual(remaining.map(\.id), [rec1.id])
    }
}
