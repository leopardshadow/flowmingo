package com.flowmingo.android

import android.app.Application
import android.database.sqlite.SQLiteDatabase
import androidx.test.core.app.ApplicationProvider
import com.flowmingo.android.data.AndroidSQLiteRecordingVault
import com.flowmingo.android.ui.AppViewModel
import com.flowmingo.core.coordinator.ClockProvider
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.SyncStatus
import com.flowmingo.core.prompt.PromptBuilder
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.sync.DictionarySyncOutcome
import com.flowmingo.core.sync.GistTokenProvider
import com.flowmingo.core.sync.GitHubGistDictionarySyncEngine
import com.flowmingo.core.sync.InMemoryDictionarySyncSettingsStore
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.nio.file.Files
import java.time.Instant

@OptIn(ExperimentalSerializationApi::class)
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = Application::class)
public class AndroidDictionarySyncE2ETest {
    private lateinit var tempDir: File
    private lateinit var dbFile: File
    private lateinit var recordingsDir: File
    private lateinit var context: Application

    private val json: Json =
        Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
            explicitNulls = false
        }

    @Before
    public fun setUp() {
        context = ApplicationProvider.getApplicationContext()
        tempDir = Files.createTempDirectory("flowmingo-android-dict-sync-e2e-").toFile()
        dbFile = File(tempDir, "vault/flowmingo.sqlite")
        recordingsDir = File(tempDir, "recordings")
    }

    @After
    public fun tearDown() {
        tempDir.deleteRecursively()
    }

    @Test
    public fun migratesLegacyAndroidSqliteSchemaIdempotentlyAndSoftDeletesWithoutPromptLeak() =
        runBlocking {
            dbFile.parentFile?.mkdirs()
            // Simulate an existing v1 Android database WITHOUT the deleted_at column.
            SQLiteDatabase.openOrCreateDatabase(dbFile, null).use { rawDb ->
                rawDb.version = 1
                rawDb.execSQL(
                    """
                    CREATE TABLE dictionary_entries (
                        id TEXT PRIMARY KEY NOT NULL,
                        term TEXT NOT NULL,
                        hints TEXT NOT NULL DEFAULT '[]',
                        note TEXT,
                        enabled INTEGER NOT NULL DEFAULT 1,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL,
                        sync_status TEXT NOT NULL DEFAULT 'localOnly'
                    );
                    """.trimIndent(),
                )
                rawDb.execSQL(
                    """
                    INSERT INTO dictionary_entries
                        (id, term, hints, note, enabled, created_at, updated_at, sync_status)
                    VALUES
                        ('legacy-a', 'Flowmingo', '["佛羅明哥"]', 'App', 1, 1700000000000, 1700000000000, 'synced'),
                        ('legacy-b', 'DeletedSecretTerm', '["old"]', NULL, 1, 1700000001000, 1700000001000, 'synced');
                    """.trimIndent(),
                )
            }

            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            ).use { vault ->
                assertEquals(2, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertFalse(vault.hasPendingDictionarySync())

                vault.deleteDictionaryEntry("legacy-b")

                assertNull(vault.fetchDictionaryEntry("legacy-b"))
                assertEquals(listOf("legacy-a"), vault.fetchDictionaryEntries(enabledOnly = false).map { it.id })
                assertEquals(listOf("legacy-a"), vault.fetchDictionaryEntries(enabledOnly = true).map { it.id })
                assertTrue(vault.hasPendingDictionarySync())

                val all = vault.getAllDictionaryEntriesIncludingDeleted()
                assertEquals(2, all.size)
                val tombstone = all.first { it.id == "legacy-b" }
                assertNotNull(tombstone.deletedAt)
                assertFalse(tombstone.enabled)
                assertEquals(SyncStatus.PENDING_UPLOAD, tombstone.syncStatus)

                val prompt = PromptBuilder().buildSystemPrompt(vault.fetchDictionaryEntries(enabledOnly = true))
                assertTrue(prompt.contains("Flowmingo"))
                assertFalse(prompt.contains("DeletedSecretTerm"))
            }

            // Reopening a second time must remain completely idempotent.
            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            ).use { vault ->
                assertEquals(1, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertEquals(2, vault.getAllDictionaryEntriesIncludingDeleted().size)
            }
        }

    @Test
    public fun tenLocalMutationsTriggerZeroImmediateGistCallsAndFlushOnceOnScheduledTickOrManualSync() =
        runBlocking {
            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            ).use { vault ->
                val settings =
                    InMemoryDictionarySyncSettingsStore(
                        gistId = "android-gist-01",
                        gistAutoSyncEnabled = true,
                        gistLastETag = "\"etag-0\"",
                    )
                var currentRemoteEntries = emptyList<DictionaryEntry>()
                var currentETag = "\"etag-0\""
                var patchCount = 0
                val requests = mutableListOf<HttpRequestData>()

                val httpClient =
                    object : HttpClientAdapter {
                        override suspend fun send(request: HttpRequestData): HttpResponseData {
                            requests.add(request)
                            return when (request.method) {
                                "GET" -> {
                                    if (request.headers["If-None-Match"] == currentETag) {
                                        HttpResponseData(statusCode = 304, body = ByteArray(0))
                                    } else {
                                        val content = json.encodeToString(currentRemoteEntries)
                                        val escaped = json.encodeToString(content)
                                        val body =
                                            """{"id":"android-gist-01","public":false,"files":{"flowmingo-dictionary.json":{"content":$escaped}}}"""
                                        HttpResponseData(
                                            statusCode = 200,
                                            body = body.toByteArray(Charsets.UTF_8),
                                            headers = mapOf("ETag" to currentETag),
                                        )
                                    }
                                }

                                "PATCH" -> {
                                    patchCount++
                                    val payload =
                                        json.parseToJsonElement(String(request.body, Charsets.UTF_8)).jsonObject
                                    val content =
                                        payload["files"]!!
                                            .jsonObject["flowmingo-dictionary.json"]!!
                                            .jsonObject["content"]!!
                                            .jsonPrimitive
                                            .content
                                    currentRemoteEntries = json.decodeFromString(content)
                                    currentETag = "\"etag-$patchCount\""
                                    HttpResponseData(
                                        statusCode = 200,
                                        body = """{"id":"android-gist-01"}""".toByteArray(Charsets.UTF_8),
                                        headers = mapOf("ETag" to currentETag),
                                    )
                                }

                                else -> error("Unexpected HTTP method ${request.method}")
                            }
                        }
                    }

                val fixedNow = Instant.parse("2026-11-22T12:00:00Z")
                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = httpClient,
                        tokenProvider =
                            object : GistTokenProvider {
                                override suspend fun currentGistToken(): String = "ghp_android_test"
                            },
                        settingsStore = settings,
                        clock =
                            object : ClockProvider {
                                override fun now(): Instant = fixedNow

                                override fun monotonicTimeSeconds(): Double = 1.0
                            },
                    )

                // 10 local mutations (7 adds + 1 edit + 1 toggle + 1 soft-delete) -> 0 immediate Gist calls
                for (i in 1..7) {
                    vault.upsertDictionaryEntry(
                        DictionaryEntry(
                            id = "android-term-$i",
                            term = "AndroidTerm$i",
                            hints = listOf("hint$i"),
                            enabled = true,
                            createdAt = fixedNow.plusSeconds(i.toLong()),
                            updatedAt = fixedNow.plusSeconds(i.toLong()),
                            syncStatus = SyncStatus.PENDING_UPLOAD,
                        ),
                    )
                }
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = "android-term-1",
                        term = "AndroidTerm1Updated",
                        hints = listOf("hint1", "updated"),
                        enabled = true,
                        createdAt = fixedNow.plusSeconds(1),
                        updatedAt = fixedNow.plusSeconds(15),
                        syncStatus = SyncStatus.PENDING_UPLOAD,
                    ),
                )
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = "android-term-2",
                        term = "AndroidTerm2",
                        hints = listOf("hint2"),
                        enabled = false,
                        createdAt = fixedNow.plusSeconds(2),
                        updatedAt = fixedNow.plusSeconds(16),
                        syncStatus = SyncStatus.PENDING_UPLOAD,
                    ),
                )
                vault.deleteDictionaryEntry("android-term-7")

                assertEquals("Local mutations must NEVER trigger immediate Gist API calls", 0, requests.size)
                assertTrue(vault.hasPendingDictionarySync())

                // Periodic tick flushes all 10 mutations in ONE single PATCH
                val tickOutcome = engine.runScheduledSyncTick(isOnline = true)
                assertTrue(tickOutcome is DictionarySyncOutcome.Synced)
                assertEquals(1, patchCount)
                assertEquals(2, requests.size) // 1 GET + 1 PATCH
                assertFalse(vault.hasPendingDictionarySync())
                assertEquals(6, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertEquals(7, currentRemoteEntries.size)
                assertNotNull(currentRemoteEntries.first { it.id == "android-term-7" }.deletedAt)

                // Subsequent manual sync with no changes gets 304 Not Modified and 0 extra PATCH
                val manualOutcome = engine.syncNow(isOnline = true)
                assertTrue(manualOutcome is DictionarySyncOutcome.NotModified)
                assertEquals(1, patchCount)
                assertEquals(3, requests.size)
            }
        }

    @Test
    public fun appViewModelMutationsNeverCallGistImmediatelyAndBatchIntoSinglePatchOnTick() =
        runBlocking {
            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            ).use { vault ->
                val settings =
                    InMemoryDictionarySyncSettingsStore(
                        gistId = "vm-gist-01",
                        gistAutoSyncEnabled = true,
                        gistLastETag = "\"vm-etag-0\"",
                    )
                var currentRemoteEntries = emptyList<DictionaryEntry>()
                var currentETag = "\"vm-etag-0\""
                var patchCount = 0
                val requests = mutableListOf<HttpRequestData>()

                val httpClient =
                    object : HttpClientAdapter {
                        override suspend fun send(request: HttpRequestData): HttpResponseData {
                            requests.add(request)
                            return when (request.method) {
                                "GET" -> {
                                    if (request.headers["If-None-Match"] == currentETag) {
                                        HttpResponseData(statusCode = 304, body = ByteArray(0))
                                    } else {
                                        val content = json.encodeToString(currentRemoteEntries)
                                        val escaped = json.encodeToString(content)
                                        val body =
                                            """{"id":"vm-gist-01","public":false,"files":{"flowmingo-dictionary.json":{"content":$escaped}}}"""
                                        HttpResponseData(
                                            statusCode = 200,
                                            body = body.toByteArray(Charsets.UTF_8),
                                            headers = mapOf("ETag" to currentETag),
                                        )
                                    }
                                }

                                "PATCH" -> {
                                    patchCount++
                                    val payload =
                                        json.parseToJsonElement(String(request.body, Charsets.UTF_8)).jsonObject
                                    val content =
                                        payload["files"]!!
                                            .jsonObject["flowmingo-dictionary.json"]!!
                                            .jsonObject["content"]!!
                                            .jsonPrimitive
                                            .content
                                    currentRemoteEntries = json.decodeFromString(content)
                                    currentETag = "\"vm-etag-$patchCount\""
                                    HttpResponseData(
                                        statusCode = 200,
                                        body = """{"id":"vm-gist-01"}""".toByteArray(Charsets.UTF_8),
                                        headers = mapOf("ETag" to currentETag),
                                    )
                                }

                                else -> error("Unexpected HTTP method ${request.method}")
                            }
                        }
                    }

                val container =
                    FlowmingoAppContainer(
                        context = context,
                        vaultOverride = vault,
                        gistHttpClientOverride = httpClient,
                        gistTokenProviderOverride =
                            object : GistTokenProvider {
                                override suspend fun currentGistToken(): String = "ghp_vm_test"
                            },
                        dictionarySyncSettingsOverride = settings,
                        onlineStateOverride = { true },
                        autoStartSyncOnBootstrap = false,
                    )
                val viewModel = AppViewModel(context, container)

                // Perform 10 local mutations through AppViewModel (7 adds + 1 edit + 1 toggle + 1 delete)
                for (i in 1..7) {
                    viewModel.saveDictionaryEntry(
                        existingId = null,
                        term = "VmTerm$i",
                        rawHints = "vmhint$i",
                        note = null,
                        enabled = true,
                    )
                }
                awaitCondition { vault.fetchDictionaryEntries(enabledOnly = false).size == 7 }

                val entries = vault.fetchDictionaryEntries(enabledOnly = false)
                viewModel.saveDictionaryEntry(
                    existingId = entries[0].id,
                    term = "VmTerm1Edited",
                    rawHints = "vmhint1, edited",
                    note = "Edited note",
                    enabled = true,
                )
                viewModel.toggleDictionaryEntryEnabled(entries[1])
                viewModel.deleteDictionaryEntry(entries[6].id)

                awaitCondition {
                    val active = vault.fetchDictionaryEntries(enabledOnly = false)
                    active.size == 6 &&
                        active.any { it.term == "VmTerm1Edited" } &&
                        active.any { it.id == entries[1].id && !it.enabled }
                }

                // Zero immediate Gist HTTP calls during all 10 UI mutations!
                assertEquals(0, requests.size)
                assertTrue(vault.hasPendingDictionarySync())

                // Trigger scheduled 5-minute sync tick -> flushes all 10 mutations in ONE single PATCH!
                viewModel.runScheduledDictionarySyncTick()
                awaitCondition { patchCount == 1 && !vault.hasPendingDictionarySync() }

                assertEquals(1, patchCount)
                assertEquals(2, requests.size) // 1 GET + 1 PATCH
                assertEquals(7, currentRemoteEntries.size)
                assertNotNull(currentRemoteEntries.first { it.id == entries[6].id }.deletedAt)
                assertTrue(viewModel.uiState.value.dictionarySyncSucceeded == true)

                // Manual sync with no new edits -> conditional GET -> 304 Not Modified, 0 extra PATCHes
                viewModel.syncDictionaryNow()
                awaitCondition { requests.size == 3 && !viewModel.uiState.value.isDictionarySyncing }
                assertEquals(1, patchCount)

                // Manual JSON export must include required schema fields (hints, enabled, syncStatus) even when default
                val exported = viewModel.exportDictionaryJson()
                assertTrue(exported.contains("\"hints\""))
                assertTrue(exported.contains("\"enabled\""))
                assertTrue(exported.contains("\"syncStatus\""))
            }
        }

    @Test
    public fun uppercaseMacOsUuidFollowedByLowercaseWindowsTombstoneLeavesZeroActiveRows() =
        runBlocking {
            val vault =
                AndroidSQLiteRecordingVault(
                    context = context,
                    databaseFile = dbFile,
                    recordingsDirectory = recordingsDir,
                    ioDispatcher = Dispatchers.Unconfined,
                )
            vault.use {
                val created = Instant.parse("2026-11-22T10:00:00Z")
                val deleted = Instant.parse("2026-11-22T10:05:00Z")
                val uppercaseId = "550E8400-E29B-41D4-A716-446655440000"
                val lowercaseId = uppercaseId.lowercase()

                // Simulate a pre-existing uppercase row (e.g. from macOS Swift UUID)
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = uppercaseId,
                        term = "Flowmingo",
                        hints = listOf("佛羅明哥"),
                        enabled = true,
                        createdAt = created,
                        updatedAt = created,
                        syncStatus = SyncStatus.SYNCED,
                    ),
                )

                // Windows deletes it and pushes lowercase UUID tombstone
                val remoteEntries =
                    listOf(
                        DictionaryEntry(
                            id = lowercaseId,
                            term = "Flowmingo",
                            hints = listOf("佛羅明哥"),
                            enabled = false,
                            createdAt = created,
                            updatedAt = deleted,
                            deletedAt = deleted,
                            syncStatus = SyncStatus.SYNCED,
                        ),
                    )
                val settings =
                    InMemoryDictionarySyncSettingsStore().apply {
                        gistId = "uuid-case-gist"
                        gistAutoSyncEnabled = true
                    }
                val httpClient =
                    object : HttpClientAdapter {
                        override suspend fun send(request: HttpRequestData): HttpResponseData {
                            val content = json.encodeToString(remoteEntries)
                            val escaped = json.encodeToString(content)
                            val body =
                                """{"id":"uuid-case-gist","public":false,"files":{"flowmingo-dictionary.json":{"content":$escaped}}}"""
                            return HttpResponseData(
                                statusCode = 200,
                                body = body.toByteArray(Charsets.UTF_8),
                                headers = mapOf("ETag" to "\"etag-tombstone\""),
                            )
                        }
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = httpClient,
                        tokenProvider =
                            object : GistTokenProvider {
                                override suspend fun currentGistToken(): String = "ghp_uuid_test"
                            },
                        settingsStore = settings,
                    )

                val outcome = engine.syncNow(isOnline = true)
                assertTrue(outcome is DictionarySyncOutcome.Synced)

                // Zero active rows (no tombstone resurrection!), 1 total canonical lowercase row
                assertEquals(0, vault.fetchDictionaryEntries(enabledOnly = false).size)
                val allRows = vault.getAllDictionaryEntriesIncludingDeleted()
                assertEquals(1, allRows.size)
                assertEquals(lowercaseId, allRows.first().id)
                assertNotNull(allRows.first().deletedAt)
            }
        }

    private suspend fun awaitCondition(
        timeoutMs: Long = 5_000L,
        predicate: suspend () -> Boolean,
    ) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (predicate()) {
                return
            }
            delay(25L)
        }
        assertTrue("Condition did not become true within ${timeoutMs}ms", predicate())
    }
}
