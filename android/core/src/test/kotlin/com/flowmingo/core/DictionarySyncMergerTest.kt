package com.flowmingo.core.sync

import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.SyncStatus
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.time.Instant

class DictionarySyncMergerTest {
    private val t0 = Instant.parse("2026-11-22T01:00:00.000Z")
    private val t1 = Instant.parse("2026-11-22T01:00:00.500Z")
    private val t2 = Instant.parse("2026-11-22T01:00:01.000Z")
    private val t3 = Instant.parse("2026-11-22T01:05:00.000Z")

    @Test
    fun `newer updatedAt wins to millisecond precision with case-insensitive UUID matching`() {
        val local =
            listOf(
                DictionaryEntry(
                    id = "11111111-1111-1111-1111-111111111111",
                    term = "Flowmingo",
                    hints = listOf("佛羅明哥"),
                    note = "Local newer",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t2,
                    syncStatus = SyncStatus.PENDING_UPLOAD,
                ),
                DictionaryEntry(
                    id = "22222222-2222-2222-2222-222222222222",
                    term = "Kubernetes",
                    hints = listOf("K8s"),
                    note = "Local older",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    syncStatus = SyncStatus.SYNCED,
                ),
            )
        val remote =
            listOf(
                DictionaryEntry(
                    id = "11111111-1111-1111-1111-111111111111".uppercase(),
                    term = "Flowmingo",
                    hints = listOf("flow mingo"),
                    note = "Remote older",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    syncStatus = SyncStatus.SYNCED,
                ),
                DictionaryEntry(
                    id = "22222222-2222-2222-2222-222222222222".uppercase(),
                    term = "Kubernetes",
                    hints = listOf("K8s", "酷柏尼提斯"),
                    note = "Remote newer",
                    enabled = false,
                    createdAt = t0,
                    updatedAt = t2,
                    syncStatus = SyncStatus.SYNCED,
                ),
            )

        val result = DictionarySyncMerger.merge(localEntries = local, remoteEntries = remote)

        assertEquals(2, result.mergedEntries.size)
        assertTrue(result.shouldPushToRemote)
        assertTrue(result.mergedEntries.all { it.syncStatus == SyncStatus.SYNCED })

        val merged1 = result.mergedEntries.first { it.id.equals("11111111-1111-1111-1111-111111111111", true) }
        assertEquals("Local newer", merged1.note)
        assertEquals(listOf("佛羅明哥"), merged1.hints)

        val merged2 = result.mergedEntries.first { it.id.equals("22222222-2222-2222-2222-222222222222", true) }
        assertEquals("Remote newer", merged2.note)
        assertFalse(merged2.enabled)
        assertEquals(listOf("K8s", "酷柏尼提斯"), merged2.hints)
    }

    @Test
    fun `tombstone wins over older active entry and prevents resurrection in both directions`() {
        val local =
            listOf(
                // Active locally, deleted remotely at newer t2 -> remote tombstone must win
                DictionaryEntry(
                    id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                    term = "DeletedOnMac",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    deletedAt = null,
                    syncStatus = SyncStatus.SYNCED,
                ),
                // Soft-deleted locally at newer t3, still active remotely at t1 -> local tombstone must win
                DictionaryEntry(
                    id = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                    term = "DeletedOnAndroid",
                    enabled = false,
                    createdAt = t0,
                    updatedAt = t3,
                    deletedAt = t3,
                    syncStatus = SyncStatus.PENDING_UPLOAD,
                ),
            )
        val remote =
            listOf(
                DictionaryEntry(
                    id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                    term = "DeletedOnMac",
                    enabled = false,
                    createdAt = t0,
                    updatedAt = t2,
                    deletedAt = t2,
                    syncStatus = SyncStatus.SYNCED,
                ),
                DictionaryEntry(
                    id = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                    term = "DeletedOnAndroid",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    deletedAt = null,
                    syncStatus = SyncStatus.SYNCED,
                ),
            )

        val result = DictionarySyncMerger.merge(localEntries = local, remoteEntries = remote)

        assertTrue(result.shouldPushToRemote)
        assertEquals(0, result.activeEntries.size)
        assertEquals(2, result.mergedEntries.size)

        val macDeleted = result.mergedEntries.first { it.id == "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" }
        assertEquals(t2, macDeleted.deletedAt)
        assertFalse(macDeleted.enabled)

        val androidDeleted = result.mergedEntries.first { it.id == "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" }
        assertEquals(t3, androidDeleted.deletedAt)
        assertFalse(androidDeleted.enabled)
    }

    @Test
    fun `equal millisecond updatedAt tie-breaker favors tombstone deterministically and is commutative`() {
        val activeEntry =
            DictionaryEntry(
                id = "cccccccc-cccc-cccc-cccc-cccccccccccc",
                term = "TieTerm",
                hints = listOf("h1"),
                enabled = true,
                createdAt = t0,
                updatedAt = t2,
                deletedAt = null,
                syncStatus = SyncStatus.PENDING_UPLOAD,
            )
        val tombstoneEntry =
            DictionaryEntry(
                id = "cccccccc-cccc-cccc-cccc-cccccccccccc",
                term = "TieTerm",
                hints = listOf("h1"),
                enabled = false,
                createdAt = t0,
                updatedAt = t2,
                deletedAt = t2,
                syncStatus = SyncStatus.SYNCED,
            )

        val forward = DictionarySyncMerger.merge(listOf(activeEntry), listOf(tombstoneEntry))
        val reverse = DictionarySyncMerger.merge(listOf(tombstoneEntry), listOf(activeEntry))

        assertNotNull(forward.mergedEntries.single().deletedAt)
        assertEquals(forward.mergedEntries, reverse.mergedEntries)

        // Two active entries with identical updatedAt must also resolve identically in either direction
        val alpha =
            DictionaryEntry(
                id = "dddddddd-dddd-dddd-dddd-dddddddddddd",
                term = "Alpha",
                hints = listOf("a"),
                enabled = true,
                createdAt = t0,
                updatedAt = t2,
            )
        val beta =
            DictionaryEntry(
                id = "dddddddd-dddd-dddd-dddd-dddddddddddd",
                term = "Beta",
                hints = listOf("b", "c"),
                enabled = true,
                createdAt = t0,
                updatedAt = t2,
            )
        val ab = DictionarySyncMerger.merge(listOf(alpha), listOf(beta))
        val ba = DictionarySyncMerger.merge(listOf(beta), listOf(alpha))
        assertEquals(ab.mergedEntries, ba.mergedEntries)
    }

    @Test
    fun `cross-device duplicate active terms merge hints and tombstone superseded id`() {
        val localEntry =
            DictionaryEntry(
                id = "local-uuid-001",
                term = "  flowmingo ",
                hints = listOf("佛羅明哥", "Flow Mingo"),
                note = "Local older note",
                enabled = true,
                createdAt = t0,
                updatedAt = t1,
                syncStatus = SyncStatus.PENDING_UPLOAD,
            )
        val remoteEntry =
            DictionaryEntry(
                id = "remote-uuid-002",
                term = "Flowmingo",
                hints = listOf("flow mingo", "福羅明哥"),
                note = "Remote newer note",
                enabled = true,
                createdAt = t0,
                updatedAt = t3,
                syncStatus = SyncStatus.SYNCED,
            )

        val result = DictionarySyncMerger.merge(listOf(localEntry), listOf(remoteEntry))

        assertTrue(result.shouldPushToRemote)
        assertEquals(1, result.activeEntries.size)

        val winner = result.activeEntries.single()
        assertEquals("remote-uuid-002", winner.id)
        assertEquals("Flowmingo", winner.term)
        assertEquals("Remote newer note", winner.note)
        assertTrue(winner.enabled)
        assertNull(winner.deletedAt)
        // Winner's hints kept first, then unique case-insensitive additions from loser
        assertEquals(listOf("flow mingo", "福羅明哥", "佛羅明哥"), winner.hints)

        val superseded = result.mergedEntries.first { it.id == "local-uuid-001" }
        assertEquals(t3, superseded.deletedAt)
        assertEquals(t3, superseded.updatedAt)
        assertFalse(superseded.enabled)
        assertEquals(SyncStatus.SYNCED, superseded.syncStatus)
    }

    @Test
    fun `shouldPushToRemote is false when merged content semantically matches remote regardless of syncStatus`() {
        val local =
            listOf(
                DictionaryEntry(
                    id = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                    term = "Flowmingo",
                    hints = listOf("佛羅明哥"),
                    note = "App",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    syncStatus = SyncStatus.LOCAL_ONLY,
                ),
            )
        val remote =
            listOf(
                DictionaryEntry(
                    id = "EEEEEEEE-EEEE-EEEE-EEEE-EEEEEEEEEEEE",
                    term = "Flowmingo",
                    hints = listOf("佛羅明哥"),
                    note = "App",
                    enabled = true,
                    createdAt = t0,
                    updatedAt = t1,
                    syncStatus = SyncStatus.SYNCED,
                ),
                DictionaryEntry(
                    id = "ffffffff-ffff-ffff-ffff-ffffffffffff",
                    term = "Kotlin",
                    hints = listOf("科特林"),
                    enabled = true,
                    createdAt = t1,
                    updatedAt = t2,
                    syncStatus = SyncStatus.SYNCED,
                ),
            )

        val result = DictionarySyncMerger.merge(localEntries = local, remoteEntries = remote)

        assertFalse(result.shouldPushToRemote, "Pulling remote-only entries must NOT trigger a redundant PATCH")
        assertTrue(result.shouldWriteLocal)
        assertEquals(2, result.activeEntries.size)
        assertTrue(result.mergedEntries.all { it.syncStatus == SyncStatus.SYNCED })
    }
}
