package com.flowmingo.core.sync

import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.SyncStatus
import java.time.Instant
import java.util.Locale

/**
 * Deterministic cross-platform LWW (Last-Write-Wins, millisecond precision) dictionary merger
 * conforming to `shared-spec/dictionary-sync.md`.
 */
public object DictionarySyncMerger {
    public fun merge(
        localEntries: List<DictionaryEntry>,
        remoteEntries: List<DictionaryEntry>,
    ): DictionaryMergeResult {
        val localById = indexByIdCaseInsensitive(localEntries)
        val remoteById = indexByIdCaseInsensitive(remoteEntries)

        // Step 1: Merge entries sharing the same UUID (case-insensitive) via millisecond LWW.
        val allIds = (localById.keys + remoteById.keys).sorted()
        val afterIdMerge = LinkedHashMap<String, DictionaryEntry>(allIds.size)
        for (normalizedId in allIds) {
            val local = localById[normalizedId]
            val remote = remoteById[normalizedId]
            val chosen =
                when {
                    local != null && remote != null -> pickWinner(local, remote)
                    local != null -> local
                    else -> remote!!
                }
            afterIdMerge[normalizedId] = chosen
        }

        // Step 2: Reconcile cross-device duplicate active terms (different IDs, same trimmed lowercase term).
        val activeGroupsByTerm =
            afterIdMerge.values
                .filter { it.deletedAt == null && it.term.trim().isNotEmpty() }
                .groupBy { normalizeTerm(it.term) }

        for ((_, group) in activeGroupsByTerm) {
            if (group.size <= 1) {
                continue
            }
            val ordered = group.sortedWith(ENTRY_WINNER_COMPARATOR)
            val winner = ordered.first()
            val losers = ordered.drop(1)
            val maxUpdatedMillis = ordered.maxOf { it.updatedAt.toEpochMilli() }
            val tombstoneInstant = Instant.ofEpochMilli(maxUpdatedMillis)

            val mergedHints = unionHintsPreservingCasing(ordered.flatMap { it.hints })
            val reconciledWinner = winner.copy(hints = mergedHints)
            afterIdMerge[normalizeId(winner.id)] = reconciledWinner

            for (loser in losers) {
                afterIdMerge[normalizeId(loser.id)] =
                    loser.copy(
                        enabled = false,
                        updatedAt = tombstoneInstant,
                        deletedAt = tombstoneInstant,
                    )
            }
        }

        // Step 3: Canonical deterministic ordering & SYNCED status for post-sync persistence.
        val mergedEntries =
            afterIdMerge.values
                .map { entry ->
                    entry.copy(
                        id = normalizeId(entry.id),
                        createdAt = Instant.ofEpochMilli(entry.createdAt.toEpochMilli()),
                        updatedAt = Instant.ofEpochMilli(entry.updatedAt.toEpochMilli()),
                        deletedAt = entry.deletedAt?.let { Instant.ofEpochMilli(it.toEpochMilli()) },
                        syncStatus = SyncStatus.SYNCED,
                    )
                }.sortedWith(
                    compareBy<DictionaryEntry> { it.createdAt.toEpochMilli() }
                        .thenBy { normalizeId(it.id) },
                )

        // Step 4: Determine whether remote PATCH or local SQLite write is needed.
        val mergedSemantic = mergedEntries.associate { normalizeId(it.id) to SemanticSnapshot.from(it) }
        val remoteSemantic = remoteById.mapValues { (_, entry) -> SemanticSnapshot.from(entry) }
        val shouldPushToRemote = mergedSemantic != remoteSemantic

        val mergedFull = mergedEntries.associate { normalizeId(it.id) to LocalSnapshot.from(it) }
        val localFull = localById.mapValues { (_, entry) -> LocalSnapshot.from(entry) }
        val shouldWriteLocal = mergedFull != localFull

        return DictionaryMergeResult(
            mergedEntries = mergedEntries,
            shouldPushToRemote = shouldPushToRemote,
            shouldWriteLocal = shouldWriteLocal,
        )
    }

    private fun indexByIdCaseInsensitive(entries: List<DictionaryEntry>): Map<String, DictionaryEntry> {
        val map = LinkedHashMap<String, DictionaryEntry>(entries.size)
        for (entry in entries) {
            val key = normalizeId(entry.id)
            val existing = map[key]
            map[key] = if (existing == null) entry else pickWinner(existing, entry)
        }
        return map
    }

    private fun pickWinner(
        a: DictionaryEntry,
        b: DictionaryEntry,
    ): DictionaryEntry = if (ENTRY_WINNER_COMPARATOR.compare(a, b) <= 0) a else b

    private fun unionHintsPreservingCasing(hints: List<String>): List<String> {
        val seen = HashSet<String>()
        val result = ArrayList<String>(hints.size)
        for (rawHint in hints) {
            val trimmed = rawHint.trim()
            if (trimmed.isEmpty()) {
                continue
            }
            val key = trimmed.lowercase(Locale.ROOT)
            if (seen.add(key)) {
                result.add(trimmed)
            }
        }
        return result
    }

    private fun normalizeId(id: String): String = id.trim().lowercase(Locale.ROOT)

    private fun normalizeTerm(term: String): String = term.trim().lowercase(Locale.ROOT)

    /**
     * Strict total order where the smaller element is the winner.
     * Commutative & deterministic across macOS, Windows, and Android:
     * 1. Newer `updatedAt` (epoch millis) wins.
     * 2. On exact millisecond tie: tombstone (`deletedAt != null`) beats active.
     * 3. If both tombstones: newer `deletedAt` wins.
     * 4. Lexicographical `term` order, then `enabled` (true before false), then higher `hints` count,
     *    then lexicographical hints, note, and normalized id.
     */
    private val ENTRY_WINNER_COMPARATOR: Comparator<DictionaryEntry> =
        Comparator { a, b ->
            val updatedCmp = b.updatedAt.toEpochMilli().compareTo(a.updatedAt.toEpochMilli())
            if (updatedCmp != 0) return@Comparator updatedCmp

            val aDeleted = a.deletedAt != null
            val bDeleted = b.deletedAt != null
            if (aDeleted != bDeleted) return@Comparator if (aDeleted) -1 else 1

            if (aDeleted && bDeleted) {
                val deletedCmp = b.deletedAt!!.toEpochMilli().compareTo(a.deletedAt!!.toEpochMilli())
                if (deletedCmp != 0) return@Comparator deletedCmp
            }

            val termCmp = a.term.compareTo(b.term)
            if (termCmp != 0) return@Comparator termCmp

            if (a.enabled != b.enabled) return@Comparator if (a.enabled) -1 else 1

            val hintsSizeCmp = b.hints.size.compareTo(a.hints.size)
            if (hintsSizeCmp != 0) return@Comparator hintsSizeCmp

            val hintsContentCmp = a.hints.joinToString("\u0000").compareTo(b.hints.joinToString("\u0000"))
            if (hintsContentCmp != 0) return@Comparator hintsContentCmp

            val noteCmp = a.note.orEmpty().compareTo(b.note.orEmpty())
            if (noteCmp != 0) return@Comparator noteCmp

            normalizeId(a.id).compareTo(normalizeId(b.id))
        }

    private data class SemanticSnapshot(
        val idLower: String,
        val term: String,
        val hints: List<String>,
        val note: String?,
        val enabled: Boolean,
        val createdAtMs: Long,
        val updatedAtMs: Long,
        val deletedAtMs: Long?,
    ) {
        companion object {
            fun from(entry: DictionaryEntry): SemanticSnapshot =
                SemanticSnapshot(
                    idLower = normalizeId(entry.id),
                    term = entry.term,
                    hints = entry.hints,
                    note = entry.note,
                    enabled = entry.enabled,
                    createdAtMs = entry.createdAt.toEpochMilli(),
                    updatedAtMs = entry.updatedAt.toEpochMilli(),
                    deletedAtMs = entry.deletedAt?.toEpochMilli(),
                )
        }
    }

    private data class LocalSnapshot(
        val semantic: SemanticSnapshot,
        val syncStatus: SyncStatus,
    ) {
        companion object {
            fun from(entry: DictionaryEntry): LocalSnapshot =
                LocalSnapshot(
                    semantic = SemanticSnapshot.from(entry),
                    syncStatus = entry.syncStatus,
                )
        }
    }
}
