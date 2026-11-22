import Foundation

/// Deterministic millisecond Last-Write-Wins (LWW) merger shared conceptually across macOS, Windows, and Android.
public enum DictionarySyncMerger {
    public static func merge(
        local localEntries: [DictionaryEntry],
        remote remoteEntries: [DictionaryEntry]
    ) -> DictionaryMergeResult {
        var resolvedById: [String: DictionaryEntry] = [:]

        for entry in localEntries {
            let key = canonicalIdKey(entry.id)
            if let existing = resolvedById[key] {
                resolvedById[key] = pickWinner(existing, entry)
            } else {
                resolvedById[key] = entry
            }
        }

        for entry in remoteEntries {
            let key = canonicalIdKey(entry.id)
            if let existing = resolvedById[key] {
                resolvedById[key] = pickWinner(existing, entry)
            } else {
                resolvedById[key] = entry
            }
        }

        reconcileDuplicateActiveTerms(in: &resolvedById)

        let mergedEntries = resolvedById.values
            .map { entry -> DictionaryEntry in
                var synced = entry
                synced.createdAt = normalizedDate(entry.createdAt)
                synced.updatedAt = normalizedDate(entry.updatedAt)
                synced.deletedAt = entry.deletedAt.map(normalizedDate)
                synced.syncStatus = .synced
                return synced
            }
            .sorted { lhs, rhs in
                let lhsCreated = epochMillis(lhs.createdAt)
                let rhsCreated = epochMillis(rhs.createdAt)
                if lhsCreated != rhsCreated {
                    return lhsCreated < rhsCreated
                }
                return canonicalIdKey(lhs.id) < canonicalIdKey(rhs.id)
            }

        let mergedSemantics = semanticMap(from: mergedEntries)
        let remoteSemantics = semanticMap(from: remoteEntries)
        let localSemantics = semanticMap(from: localEntries)

        let shouldPushToRemote = mergedSemantics != remoteSemantics
        let localChangedCount = countSemanticDifferences(target: mergedSemantics, baseline: localSemantics)
        let hasRemoteChangesForLocal = localChangedCount > 0

        return DictionaryMergeResult(
            mergedEntries: mergedEntries,
            shouldPushToRemote: shouldPushToRemote,
            hasRemoteChangesForLocal: hasRemoteChangesForLocal,
            localChangedCount: localChangedCount
        )
    }

    public static func epochMillis(_ date: Date) -> Int64 {
        Int64((date.timeIntervalSince1970 * 1000.0).rounded())
    }

    private static func normalizedDate(_ date: Date) -> Date {
        Date(timeIntervalSince1970: Double(epochMillis(date)) / 1000.0)
    }

    private static func canonicalIdKey(_ id: UUID) -> String {
        id.uuidString.lowercased()
    }

    private static func normalizedTermKey(_ term: String) -> String {
        term.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }

    private static func pickWinner(_ lhs: DictionaryEntry, _ rhs: DictionaryEntry) -> DictionaryEntry {
        isPreferred(lhs, over: rhs) ? lhs : rhs
    }

    private static func isPreferred(_ lhs: DictionaryEntry, over rhs: DictionaryEntry) -> Bool {
        let lhsUpdated = epochMillis(lhs.updatedAt)
        let rhsUpdated = epochMillis(rhs.updatedAt)
        if lhsUpdated != rhsUpdated {
            return lhsUpdated > rhsUpdated
        }

        let lhsDeleted = lhs.deletedAt != nil
        let rhsDeleted = rhs.deletedAt != nil
        if lhsDeleted != rhsDeleted {
            return lhsDeleted
        }
        if let lhsDeletedAt = lhs.deletedAt, let rhsDeletedAt = rhs.deletedAt {
            let lhsDelMs = epochMillis(lhsDeletedAt)
            let rhsDelMs = epochMillis(rhsDeletedAt)
            if lhsDelMs != rhsDelMs {
                return lhsDelMs > rhsDelMs
            }
        }

        return breakActiveTie(lhs, over: rhs)
    }

    private static func breakActiveTie(_ lhs: DictionaryEntry, over rhs: DictionaryEntry) -> Bool {
        if lhs.term != rhs.term {
            return lhs.term < rhs.term
        }
        if lhs.enabled != rhs.enabled {
            return lhs.enabled
        }
        if lhs.hints.count != rhs.hints.count {
            return lhs.hints.count > rhs.hints.count
        }
        let lhsHintsKey = lhs.hints.joined(separator: "\0")
        let rhsHintsKey = rhs.hints.joined(separator: "\0")
        if lhsHintsKey != rhsHintsKey {
            return lhsHintsKey < rhsHintsKey
        }
        let lhsNote = lhs.note ?? ""
        let rhsNote = rhs.note ?? ""
        if lhsNote != rhsNote {
            return lhsNote < rhsNote
        }
        return canonicalIdKey(lhs.id) < canonicalIdKey(rhs.id)
    }

    private static func reconcileDuplicateActiveTerms(in resolvedById: inout [String: DictionaryEntry]) {
        var groups: [String: [DictionaryEntry]] = [:]
        for entry in resolvedById.values where entry.deletedAt == nil {
            let termKey = normalizedTermKey(entry.term)
            guard !termKey.isEmpty else {
                continue
            }
            groups[termKey, default: []].append(entry)
        }

        for entries in groups.values where entries.count > 1 {
            let sorted = entries.sorted { isPreferred($0, over: $1) }
            guard var winner = sorted.first else {
                continue
            }

            winner.hints = mergeHintsUnion(from: sorted)
            let maxUpdatedMs = sorted.map { epochMillis($0.updatedAt) }.max() ?? epochMillis(winner.updatedAt)
            let maxUpdatedDate = Date(timeIntervalSince1970: Double(maxUpdatedMs) / 1000.0)
            resolvedById[canonicalIdKey(winner.id)] = winner

            for duplicate in sorted.dropFirst() {
                var tombstone = duplicate
                tombstone.enabled = false
                tombstone.deletedAt = maxUpdatedDate
                tombstone.updatedAt = maxUpdatedDate
                tombstone.syncStatus = .synced
                resolvedById[canonicalIdKey(tombstone.id)] = tombstone
            }
        }
    }

    private static func mergeHintsUnion(from entries: [DictionaryEntry]) -> [String] {
        var seen = Set<String>()
        var union: [String] = []
        for entry in entries {
            for rawHint in entry.hints {
                let trimmed = rawHint.trimmingCharacters(in: .whitespacesAndNewlines)
                guard !trimmed.isEmpty else {
                    continue
                }
                let lowered = trimmed.lowercased()
                if seen.insert(lowered).inserted {
                    union.append(trimmed)
                }
            }
        }
        return union
    }

    private static func semanticMap(from entries: [DictionaryEntry]) -> [String: SemanticEntry] {
        var result: [String: SemanticEntry] = [:]
        for entry in entries {
            let key = canonicalIdKey(entry.id)
            result[key] = SemanticEntry(entry: entry)
        }
        return result
    }

    private static func countSemanticDifferences(
        target: [String: SemanticEntry],
        baseline: [String: SemanticEntry]
    ) -> Int {
        let allKeys = Set(target.keys).union(baseline.keys)
        var changed = 0
        for key in allKeys where target[key] != baseline[key] {
            changed += 1
        }
        return changed
    }
}

private struct SemanticEntry: Equatable {
    let id: String
    let term: String
    let hints: [String]
    let note: String?
    let enabled: Bool
    let createdAtMs: Int64
    let updatedAtMs: Int64
    let deletedAtMs: Int64?

    init(entry: DictionaryEntry) {
        self.id = entry.id.uuidString.lowercased()
        self.term = entry.term
        self.hints = entry.hints
        self.note = entry.note
        self.enabled = entry.enabled
        self.createdAtMs = DictionarySyncMerger.epochMillis(entry.createdAt)
        self.updatedAtMs = DictionarySyncMerger.epochMillis(entry.updatedAt)
        self.deletedAtMs = entry.deletedAt.map(DictionarySyncMerger.epochMillis)
    }
}
