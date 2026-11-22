import FlowmingoCore
import Foundation
import XCTest

final class DictionarySyncMergerTests: XCTestCase {
    private func date(ms: Int64) -> Date {
        Date(timeIntervalSince1970: Double(ms) / 1000.0)
    }

    func testSameIdNewerMillisecondTimestampWins() throws {
        let sharedId = UUID()
        let created = date(ms: 1_700_000_000_000)

        let olderLocal = DictionaryEntry(
            id: sharedId,
            term: "Flowmingo",
            hints: ["old hint"],
            note: "Old note",
            enabled: true,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_001_000),
            syncStatus: .synced
        )
        let newerRemote = DictionaryEntry(
            id: sharedId,
            term: "Flowmingo",
            hints: ["new hint"],
            note: "New note",
            enabled: false,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_001_001),
            syncStatus: .synced
        )

        let remoteWins = DictionarySyncMerger.merge(local: [olderLocal], remote: [newerRemote])
        XCTAssertEqual(remoteWins.mergedEntries.count, 1)
        let winner = try XCTUnwrap(remoteWins.mergedEntries.first)
        XCTAssertEqual(winner.hints, ["new hint"])
        XCTAssertEqual(winner.note, "New note")
        XCTAssertFalse(winner.enabled)
        XCTAssertEqual(winner.syncStatus, .synced)
        XCTAssertFalse(remoteWins.shouldPushToRemote)
        XCTAssertTrue(remoteWins.hasRemoteChangesForLocal)

        let localWins = DictionarySyncMerger.merge(local: [newerRemote], remote: [olderLocal])
        let localWinner = try XCTUnwrap(localWins.mergedEntries.first)
        XCTAssertEqual(localWinner.hints, ["new hint"])
        XCTAssertTrue(localWins.shouldPushToRemote)
        XCTAssertFalse(localWins.hasRemoteChangesForLocal)
    }

    func testTombstonePropagationBeatsOlderActiveEntryInBothDirections() throws {
        let sharedId = UUID()
        let created = date(ms: 1_700_000_000_000)

        let activeEntry = DictionaryEntry(
            id: sharedId,
            term: "WhisperKit",
            hints: ["微斯帕"],
            enabled: true,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_002_000),
            deletedAt: nil,
            syncStatus: .synced
        )
        let deletedEntry = DictionaryEntry(
            id: sharedId,
            term: "WhisperKit",
            hints: ["微斯帕"],
            enabled: false,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_003_000),
            deletedAt: date(ms: 1_700_000_003_000),
            syncStatus: .pendingUpload
        )

        let remoteDeleted = DictionarySyncMerger.merge(local: [activeEntry], remote: [deletedEntry])
        let pulled = try XCTUnwrap(remoteDeleted.mergedEntries.first)
        XCTAssertNotNil(pulled.deletedAt)
        XCTAssertFalse(pulled.enabled)
        XCTAssertFalse(remoteDeleted.shouldPushToRemote)
        XCTAssertTrue(remoteDeleted.hasRemoteChangesForLocal)

        let localDeleted = DictionarySyncMerger.merge(local: [deletedEntry], remote: [activeEntry])
        let pushed = try XCTUnwrap(localDeleted.mergedEntries.first)
        XCTAssertNotNil(pushed.deletedAt)
        XCTAssertFalse(pushed.enabled)
        XCTAssertTrue(localDeleted.shouldPushToRemote)
        XCTAssertFalse(localDeleted.hasRemoteChangesForLocal)
    }

    func testEqualMillisecondTieBreakerPrefersTombstoneAndIsCommutative() throws {
        let sharedId = UUID()
        let timestamp = date(ms: 1_700_000_005_000)

        let active = DictionaryEntry(
            id: sharedId,
            term: "Gemini",
            hints: ["雙子星"],
            enabled: true,
            createdAt: timestamp,
            updatedAt: timestamp,
            deletedAt: nil
        )
        let tombstone = DictionaryEntry(
            id: sharedId,
            term: "Gemini",
            hints: ["雙子星"],
            enabled: false,
            createdAt: timestamp,
            updatedAt: timestamp,
            deletedAt: timestamp
        )

        let forward = DictionarySyncMerger.merge(local: [active], remote: [tombstone])
        let reverse = DictionarySyncMerger.merge(local: [tombstone], remote: [active])
        XCTAssertNotNil(forward.mergedEntries.first?.deletedAt)
        XCTAssertEqual(forward.mergedEntries, reverse.mergedEntries)

        let variantA = DictionaryEntry(
            id: sharedId,
            term: "AlphaTerm",
            hints: ["a"],
            enabled: true,
            createdAt: timestamp,
            updatedAt: timestamp
        )
        let variantB = DictionaryEntry(
            id: sharedId,
            term: "BetaTerm",
            hints: ["a", "b"],
            enabled: true,
            createdAt: timestamp,
            updatedAt: timestamp
        )

        let abMerge = DictionarySyncMerger.merge(local: [variantA], remote: [variantB])
        let baMerge = DictionarySyncMerger.merge(local: [variantB], remote: [variantA])
        XCTAssertEqual(abMerge.mergedEntries, baMerge.mergedEntries)
        XCTAssertEqual(abMerge.mergedEntries.first?.term, "AlphaTerm")
    }

    func testCrossDeviceDuplicateActiveTermMergesHintsUnionAndTombstonesLoser() throws {
        let localId = UUID()
        let remoteId = UUID()
        let created = date(ms: 1_700_000_000_000)

        let localEntry = DictionaryEntry(
            id: localId,
            term: "Flowmingo",
            hints: ["佛羅明哥", "flow mingo"],
            note: "Local note",
            enabled: true,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_010_000),
            syncStatus: .pendingUpload
        )
        let remoteEntry = DictionaryEntry(
            id: remoteId,
            term: "  flowmingo ",
            hints: ["Flow Mingo", "flaming go"],
            note: "Remote note",
            enabled: true,
            createdAt: created,
            updatedAt: date(ms: 1_700_000_020_000),
            syncStatus: .synced
        )

        let result = DictionarySyncMerger.merge(local: [localEntry], remote: [remoteEntry])
        XCTAssertTrue(result.shouldPushToRemote)
        XCTAssertTrue(result.hasRemoteChangesForLocal)
        XCTAssertEqual(result.mergedEntries.count, 2)

        let winner = try XCTUnwrap(result.mergedEntries.first(where: { $0.id == remoteId }))
        XCTAssertNil(winner.deletedAt)
        XCTAssertEqual(winner.note, "Remote note")
        XCTAssertEqual(winner.hints, ["Flow Mingo", "flaming go", "佛羅明哥"])

        let loser = try XCTUnwrap(result.mergedEntries.first(where: { $0.id == localId }))
        XCTAssertNotNil(loser.deletedAt)
        XCTAssertFalse(loser.enabled)
        XCTAssertEqual(loser.deletedAt, date(ms: 1_700_000_020_000))
    }

    func testShouldPushToRemoteIsFalseWhenRemoteAlreadyMatchesSemantically() {
        let id = UUID()
        let created = date(ms: 1_700_000_000_000)
        let updated = date(ms: 1_700_000_001_500)

        let local = DictionaryEntry(
            id: id,
            term: "SwiftUI",
            hints: ["swift ui"],
            note: "Apple framework",
            enabled: true,
            createdAt: created,
            updatedAt: updated,
            deletedAt: nil,
            syncStatus: .localOnly
        )
        let remote = DictionaryEntry(
            id: id,
            term: "SwiftUI",
            hints: ["swift ui"],
            note: "Apple framework",
            enabled: true,
            createdAt: created,
            updatedAt: updated,
            deletedAt: nil,
            syncStatus: .synced
        )

        let result = DictionarySyncMerger.merge(local: [local], remote: [remote])
        XCTAssertFalse(result.shouldPushToRemote)
        XCTAssertFalse(result.hasRemoteChangesForLocal)
        XCTAssertEqual(result.localChangedCount, 0)
        XCTAssertEqual(result.mergedEntries.first?.syncStatus, .synced)
    }

    func testISO8601CodecParsesFractionalNonFractionalAndDotNetSevenDigits() throws {
        XCTAssertNotNil(DictionarySyncCodec.parseISO8601("2026-11-22T10:00:00Z"))
        XCTAssertNotNil(DictionarySyncCodec.parseISO8601("2026-11-22T10:00:00.123Z"))
        XCTAssertNotNil(DictionarySyncCodec.parseISO8601("2026-11-22T10:00:00.1234567Z"))
        XCTAssertNotNil(DictionarySyncCodec.parseISO8601("2026-11-22T18:00:00.5+08:00"))

        let entryId = UUID()
        let payload = """
            [
              {
                "id": "\(entryId.uuidString)",
                "term": "Flowmingo",
                "hints": ["佛羅明哥"],
                "note": null,
                "enabled": true,
                "createdAt": "2026-11-22T10:00:00Z",
                "updatedAt": "2026-11-22T10:00:01.1234567Z",
                "deletedAt": null,
                "syncStatus": "synced"
              }
            ]
            """
        let decoded = try DictionarySyncCodec.decodeEntries(from: Data(payload.utf8))
        XCTAssertEqual(decoded.count, 1)
        XCTAssertEqual(decoded.first?.id, entryId)
        XCTAssertNil(decoded.first?.deletedAt)

        let encoded = try DictionarySyncCodec.encodeEntries(decoded)
        let roundTripped = try DictionarySyncCodec.decodeEntries(from: Data(encoded.utf8))
        XCTAssertEqual(roundTripped.count, 1)
        XCTAssertEqual(roundTripped.first?.term, "Flowmingo")
    }

    func testSubMillisecondDatesAndDotNetTicksDoNotPingPong() throws {
        let entryId = UUID()
        let subMsDate = Date(timeIntervalSince1970: 1_700_000_001.1239)
        let ieeeUnderMsDate = Date(timeIntervalSince1970: Double(1_700_000_001_001) / 1000.0)
        let local = DictionaryEntry(
            id: entryId,
            term: "Flowmingo",
            hints: ["佛羅明哥"],
            note: nil,
            enabled: true,
            createdAt: ieeeUnderMsDate,
            updatedAt: subMsDate,
            syncStatus: .pendingUpload
        )

        let encoded = try DictionarySyncCodec.encodeEntries([local])
        let remote = try DictionarySyncCodec.decodeEntries(from: Data(encoded.utf8))
        let secondPass = DictionarySyncMerger.merge(local: [local], remote: remote)
        XCTAssertFalse(secondPass.shouldPushToRemote)

        let dotNetDate = try XCTUnwrap(DictionarySyncCodec.parseISO8601("2026-11-22T10:00:01.1239000+00:00"))
        let expectedDate = try XCTUnwrap(DictionarySyncCodec.parseISO8601("2026-11-22T10:00:01.123Z"))
        XCTAssertEqual(
            DictionarySyncMerger.epochMillis(dotNetDate),
            DictionarySyncMerger.epochMillis(expectedDate)
        )
    }
}
