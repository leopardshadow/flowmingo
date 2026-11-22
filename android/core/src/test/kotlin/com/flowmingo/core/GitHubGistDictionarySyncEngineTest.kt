package com.flowmingo.core.sync

import com.flowmingo.core.FakeClock
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.SyncStatus
import com.flowmingo.core.prompt.PromptBuilder
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.storage.JdbcSQLiteRecordingVault
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.nio.file.Path
import java.sql.DriverManager
import java.time.Instant

@OptIn(ExperimentalSerializationApi::class)
class GitHubGistDictionarySyncEngineTest {
    @TempDir
    lateinit var tempDir: Path

    private val json =
        Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
            explicitNulls = false
        }

    private fun openVault(name: String = "flowmingo.sqlite"): JdbcSQLiteRecordingVault =
        JdbcSQLiteRecordingVault(
            databaseFile = tempDir.resolve(name).toFile(),
            recordingsDirectory = tempDir.resolve("recordings").toFile(),
        )

    @Test
    fun `migrates legacy SQLite DB without deleted_at idempotently and excludes tombstones from prompt`() =
        runTest {
            val dbFile = tempDir.resolve("legacy.sqlite").toFile()
            // Create legacy v1 schema WITHOUT deleted_at column
            DriverManager.getConnection("jdbc:sqlite:${dbFile.absolutePath}").use { conn ->
                conn.createStatement().use { stmt ->
                    stmt.execute(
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
                    stmt.execute(
                        """
                        INSERT INTO dictionary_entries
                            (id, term, hints, note, enabled, created_at, updated_at, sync_status)
                        VALUES
                            ('legacy-1', 'Flowmingo', '["佛羅明哥"]', 'App', 1, 1700000000000, 1700000000000, 'synced'),
                            ('legacy-2', 'ObsoleteTerm', '["old"]', NULL, 1, 1700000001000, 1700000001000, 'synced');
                        """.trimIndent(),
                    )
                }
            }

            // First open triggers idempotent migration
            JdbcSQLiteRecordingVault(dbFile, tempDir.resolve("rec1").toFile()).use { vault ->
                assertEquals(2, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertFalse(vault.hasPendingDictionarySync())

                vault.deleteDictionaryEntry("legacy-2")

                // Normal queries and PromptBuilder MUST NEVER see deleted entry
                assertNull(vault.fetchDictionaryEntry("legacy-2"))
                val active = vault.fetchDictionaryEntries(enabledOnly = false)
                assertEquals(listOf("legacy-1"), active.map { it.id })
                val enabled = vault.fetchDictionaryEntries(enabledOnly = true)
                assertEquals(listOf("legacy-1"), enabled.map { it.id })

                // Sync query MUST retain tombstone with pendingUpload
                assertTrue(vault.hasPendingDictionarySync())
                val allIncludingDeleted = vault.getAllDictionaryEntriesIncludingDeleted()
                assertEquals(2, allIncludingDeleted.size)
                val tombstone = allIncludingDeleted.first { it.id == "legacy-2" }
                assertNotNull(tombstone.deletedAt)
                assertFalse(tombstone.enabled)
                assertEquals(SyncStatus.PENDING_UPLOAD, tombstone.syncStatus)

                // Even if tombstones are passed directly to PromptBuilder, they must NEVER appear in the prompt
                val prompt = PromptBuilder().buildSystemPrompt(allIncludingDeleted)
                assertTrue(prompt.contains("Flowmingo"))
                assertFalse(prompt.contains("ObsoleteTerm"))
            }

            // Second open must be idempotent without failing on duplicate column
            JdbcSQLiteRecordingVault(dbFile, tempDir.resolve("rec1").toFile()).use { vault ->
                assertEquals(1, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertEquals(2, vault.getAllDictionaryEntriesIncludingDeleted().size)
            }
        }

    @Test
    fun `auto-discovers secret gist preferring private and newest then pulls without redundant PATCH`() =
        runTest {
            openVault().use { vault ->
                val clock = FakeClock(Instant.parse("2026-11-22T10:00:00Z"))
                val settings = InMemoryDictionarySyncSettingsStore(gistId = null)
                val remoteEntry =
                    DictionaryEntry(
                        id = "remote-1",
                        term = "Flowmingo",
                        hints = listOf("佛羅明哥"),
                        note = "Synced from macOS",
                        enabled = true,
                        createdAt = Instant.parse("2026-11-22T09:00:00Z"),
                        updatedAt = Instant.parse("2026-11-22T09:30:00Z"),
                        syncStatus = SyncStatus.SYNCED,
                    )
                val gistListJson =
                    """
                    [
                      {
                        "id": "public-newer-gist",
                        "public": true,
                        "updated_at": "2026-11-22T09:59:00Z",
                        "files": { "flowmingo-dictionary.json": {} }
                      },
                      {
                        "id": "secret-older-gist",
                        "public": false,
                        "updated_at": "2026-11-22T08:00:00Z",
                        "files": { "flowmingo-dictionary.json": {} }
                      },
                      {
                        "id": "secret-newest-gist",
                        "public": false,
                        "updated_at": "2026-11-22T09:30:00Z",
                        "files": { "flowmingo-dictionary.json": {} }
                      }
                    ]
                    """.trimIndent()
                val gistDetailJson = gistDetailPayload("secret-newest-gist", listOf(remoteEntry))

                val client =
                    RecordingHttpClient { req ->
                        when {
                            req.method == "GET" && req.url.endsWith("/gists?per_page=100") ->
                                HttpResponseData(200, gistListJson.toByteArray())

                            req.method == "GET" && req.url.endsWith("/gists/secret-newest-gist") ->
                                HttpResponseData(
                                    statusCode = 200,
                                    body = gistDetailJson.toByteArray(),
                                    headers = mapOf("ETag" to "\"etag-v1\""),
                                )

                            else -> error("Unexpected request: ${req.method} ${req.url}")
                        }
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_test_token"),
                        settingsStore = settings,
                        clock = clock,
                    )

                val outcome = engine.syncNow(isOnline = true)
                assertTrue(outcome is DictionarySyncOutcome.Synced)
                val synced = outcome as DictionarySyncOutcome.Synced
                assertEquals("secret-newest-gist", synced.gistId)
                assertFalse(synced.pushedToRemote)
                assertFalse(synced.createdNewGist)
                assertEquals(1, synced.activeEntryCount)

                assertEquals("secret-newest-gist", settings.gistId)
                assertEquals("\"etag-v1\"", settings.gistLastETag)
                assertEquals(clock.now(), settings.gistLastSyncedAt)

                // Verify zero PATCH calls and required GitHub headers
                assertEquals(2, client.requests.size)
                assertTrue(client.requests.none { it.method == "PATCH" })
                val firstReq = client.requests.first()
                assertEquals("Bearer ghp_test_token", firstReq.headers["Authorization"])
                assertEquals("application/vnd.github+json", firstReq.headers["Accept"])
                assertEquals("2022-11-28", firstReq.headers["X-GitHub-Api-Version"])
                assertEquals("Flowmingo", firstReq.headers["User-Agent"])

                val localEntries = vault.fetchDictionaryEntries(enabledOnly = false)
                assertEquals(listOf("Flowmingo"), localEntries.map { it.term })
                assertEquals(SyncStatus.SYNCED, localEntries.single().syncStatus)
                assertFalse(vault.hasPendingDictionarySync())
            }
        }

    @Test
    fun `auto-creates secret gist with public false when no matching gist exists`() =
        runTest {
            openVault().use { vault ->
                val clock = FakeClock(Instant.parse("2026-11-22T10:00:00Z"))
                val settings = InMemoryDictionarySyncSettingsStore(gistId = null)
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = "local-1",
                        term = "Flowmingo",
                        hints = listOf("佛羅明哥"),
                        enabled = true,
                        createdAt = clock.now(),
                        updatedAt = clock.now(),
                        syncStatus = SyncStatus.PENDING_UPLOAD,
                    ),
                )

                val client =
                    RecordingHttpClient { req ->
                        when {
                            req.method == "GET" && req.url.endsWith("/gists?per_page=100") ->
                                HttpResponseData(200, "[]".toByteArray())

                            req.method == "POST" && req.url.endsWith("/gists") ->
                                HttpResponseData(
                                    statusCode = 201,
                                    body = """{"id":"created-secret-gist-99"}""".toByteArray(),
                                    headers = mapOf("ETag" to "\"etag-created\""),
                                )

                            else -> error("Unexpected request: ${req.method} ${req.url}")
                        }
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_create"),
                        settingsStore = settings,
                        clock = clock,
                    )

                val outcome = engine.syncNow(isOnline = true)
                assertTrue(outcome is DictionarySyncOutcome.Synced)
                val synced = outcome as DictionarySyncOutcome.Synced
                assertEquals("created-secret-gist-99", synced.gistId)
                assertTrue(synced.createdNewGist)
                assertTrue(synced.pushedToRemote)
                assertEquals("created-secret-gist-99", settings.gistId)
                assertEquals("\"etag-created\"", settings.gistLastETag)

                val postReq = client.requests.last()
                assertEquals("POST", postReq.method)
                val payload = json.parseToJsonElement(String(postReq.body, Charsets.UTF_8)).jsonObject
                assertFalse(payload["public"]!!.jsonPrimitive.boolean, "Secret Gist MUST have public=false")
                assertEquals(
                    GitHubGistDictionarySyncEngine.GIST_DESCRIPTION,
                    payload["description"]!!.jsonPrimitive.content,
                )
                val contentText =
                    payload["files"]!!
                        .jsonObject[GitHubGistDictionarySyncEngine.GIST_FILENAME]!!
                        .jsonObject["content"]!!
                        .jsonPrimitive
                        .content
                val uploadedArray = json.parseToJsonElement(contentText).jsonArray
                assertEquals(1, uploadedArray.size)
                assertEquals("synced", uploadedArray[0].jsonObject["syncStatus"]!!.jsonPrimitive.content)
                assertFalse(vault.hasPendingDictionarySync())
            }
        }

    @Test
    fun `conditional GET with If-None-Match returns 304 Not Modified with zero writes and zero PATCH`() =
        runTest {
            openVault().use { vault ->
                val clock = FakeClock(Instant.parse("2026-11-22T10:05:00Z"))
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = "e1",
                        term = "Flowmingo",
                        createdAt = clock.now().minusSeconds(60),
                        updatedAt = clock.now().minusSeconds(60),
                        syncStatus = SyncStatus.SYNCED,
                    ),
                )
                val settings =
                    InMemoryDictionarySyncSettingsStore(
                        gistId = "gist-123",
                        gistAutoSyncEnabled = true,
                        gistLastETag = "\"etag-v5\"",
                    )

                val client =
                    RecordingHttpClient { req ->
                        assertEquals("GET", req.method)
                        assertEquals("\"etag-v5\"", req.headers["If-None-Match"])
                        HttpResponseData(statusCode = 304, body = ByteArray(0))
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_etag"),
                        settingsStore = settings,
                        clock = clock,
                    )

                val outcome = engine.runScheduledSyncTick(isOnline = true)
                assertTrue(outcome is DictionarySyncOutcome.NotModified)
                assertEquals(1, client.requests.size)
                assertEquals(clock.now(), settings.gistLastSyncedAt)
            }
        }

    @Test
    fun `batches 10 local mutations into a single PATCH on scheduled tick then uses ETag 304 on next tick`() =
        runTest {
            openVault().use { vault ->
                val clock = FakeClock(Instant.parse("2026-11-22T10:00:00Z"))
                val settings =
                    InMemoryDictionarySyncSettingsStore(
                        gistId = "gist-batch",
                        gistAutoSyncEnabled = true,
                        gistLastETag = "\"etag-initial\"",
                    )

                var patchCount = 0
                val client =
                    RecordingHttpClient { req ->
                        when {
                            req.method == "GET" && req.headers["If-None-Match"] == "\"etag-after-batch\"" ->
                                HttpResponseData(304, ByteArray(0))

                            req.method == "GET" && req.url.endsWith("/gists/gist-batch") ->
                                HttpResponseData(
                                    statusCode = 200,
                                    body = gistDetailPayload("gist-batch", emptyList()).toByteArray(),
                                    headers = mapOf("ETag" to "\"etag-initial\""),
                                )

                            req.method == "PATCH" && req.url.endsWith("/gists/gist-batch") -> {
                                patchCount++
                                HttpResponseData(
                                    statusCode = 200,
                                    body = """{"id":"gist-batch"}""".toByteArray(),
                                    headers = mapOf("ETag" to "\"etag-after-batch\""),
                                )
                            }

                            else -> error("Unexpected request: ${req.method} ${req.url}")
                        }
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_batch"),
                        settingsStore = settings,
                        clock = clock,
                    )

                // Perform 10 local mutations (8 inserts, 1 edit, 1 soft-delete) -> 0 immediate HTTP calls
                for (i in 1..8) {
                    vault.upsertDictionaryEntry(
                        DictionaryEntry(
                            id = "batch-$i",
                            term = "Term$i",
                            hints = listOf("hint$i"),
                            enabled = true,
                            createdAt = clock.now().plusSeconds(i.toLong()),
                            updatedAt = clock.now().plusSeconds(i.toLong()),
                            syncStatus = SyncStatus.PENDING_UPLOAD,
                        ),
                    )
                }
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        id = "batch-1",
                        term = "Term1Edited",
                        hints = listOf("hint1", "edited"),
                        enabled = true,
                        createdAt = clock.now().plusSeconds(1),
                        updatedAt = clock.now().plusSeconds(20),
                        syncStatus = SyncStatus.PENDING_UPLOAD,
                    ),
                )
                vault.deleteDictionaryEntry("batch-8")

                assertEquals(0, client.requests.size)
                assertTrue(vault.hasPendingDictionarySync())

                // Tick 1: flushes all 10 mutations in exactly ONE PATCH (no If-None-Match because pending)
                val firstTick = engine.runScheduledSyncTick(isOnline = true)
                assertTrue(firstTick is DictionarySyncOutcome.Synced)
                assertEquals(1, patchCount)
                val getReq = client.requests[0]
                assertNull(getReq.headers["If-None-Match"])
                val patchReq = client.requests[1]
                val patchPayload = json.parseToJsonElement(String(patchReq.body, Charsets.UTF_8)).jsonObject
                val contentText =
                    patchPayload["files"]!!
                        .jsonObject[GitHubGistDictionarySyncEngine.GIST_FILENAME]!!
                        .jsonObject["content"]!!
                        .jsonPrimitive
                        .content
                val uploaded = json.decodeFromString<List<DictionaryEntry>>(contentText)
                assertEquals(8, uploaded.size)
                assertEquals("Term1Edited", uploaded.first { it.id == "batch-1" }.term)
                assertNotNull(uploaded.first { it.id == "batch-8" }.deletedAt)
                assertFalse(vault.hasPendingDictionarySync())

                // Tick 2: no pending edits -> conditional GET with If-None-Match -> 304 Not Modified!
                val secondTick = engine.runScheduledSyncTick(isOnline = true)
                assertTrue(secondTick is DictionarySyncOutcome.NotModified)
                assertEquals(1, patchCount)
                assertEquals(3, client.requests.size)
            }
        }

    @Test
    fun `single-flight mutex prevents overlapping concurrent sync executions`() =
        runTest {
            openVault().use { vault ->
                val settings = InMemoryDictionarySyncSettingsStore(gistId = "gist-lock")
                val gate = CompletableDeferred<Unit>()
                val requestStarted = CompletableDeferred<Unit>()
                val client =
                    RecordingHttpClient { _ ->
                        requestStarted.complete(Unit)
                        gate.await()
                        HttpResponseData(
                            statusCode = 200,
                            body = gistDetailPayload("gist-lock", emptyList()).toByteArray(),
                            headers = mapOf("ETag" to "\"etag-lock\""),
                        )
                    }

                val engine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_lock"),
                        settingsStore = settings,
                    )

                val first = async { engine.syncNow(isOnline = true) }
                requestStarted.await()

                val second = engine.syncNow(isOnline = true)
                assertEquals(DictionarySyncOutcome.SkippedInFlight, second)

                gate.complete(Unit)
                val firstOutcome = first.await()
                assertTrue(firstOutcome is DictionarySyncOutcome.Synced)
                assertEquals(1, client.requests.size)
            }
        }

    @Test
    fun `maps HTTP 401, 403 auth, 403 rate-limit, 404, 429, 5xx, timeout, offline and preserves pendingUpload`() =
        runTest {
            val cases =
                listOf(
                    ErrorCase(
                        name = "401 Unauthorized",
                        handler = { HttpResponseData(401, """{"message":"Bad credentials"}""".toByteArray()) },
                        expectedKind = DictionarySyncErrorKind.AUTH_INVALID,
                        expectedRetryable = false,
                    ),
                    ErrorCase(
                        name = "403 Forbidden (missing gist scope)",
                        handler = { HttpResponseData(403, """{"message":"Resource not accessible"}""".toByteArray()) },
                        expectedKind = DictionarySyncErrorKind.AUTH_INVALID,
                        expectedRetryable = false,
                    ),
                    ErrorCase(
                        name = "403 Rate Limit",
                        handler = {
                            HttpResponseData(
                                statusCode = 403,
                                body = """{"message":"API rate limit exceeded"}""".toByteArray(),
                                headers = mapOf("X-RateLimit-Remaining" to "0"),
                            )
                        },
                        expectedKind = DictionarySyncErrorKind.RATE_LIMITED,
                        expectedRetryable = true,
                    ),
                    ErrorCase(
                        name = "404 Not Found",
                        handler = { HttpResponseData(404, """{"message":"Not Found"}""".toByteArray()) },
                        expectedKind = DictionarySyncErrorKind.GIST_NOT_FOUND,
                        expectedRetryable = false,
                    ),
                    ErrorCase(
                        name = "429 Too Many Requests",
                        handler = { HttpResponseData(429, """{"message":"Too many requests"}""".toByteArray()) },
                        expectedKind = DictionarySyncErrorKind.RATE_LIMITED,
                        expectedRetryable = true,
                    ),
                    ErrorCase(
                        name = "503 Server Error",
                        handler = { HttpResponseData(503, """{"message":"Service Unavailable"}""".toByteArray()) },
                        expectedKind = DictionarySyncErrorKind.SERVER_ERROR,
                        expectedRetryable = true,
                    ),
                    ErrorCase(
                        name = "Offline UnknownHostException",
                        handler = { throw UnknownHostException("api.github.com") },
                        expectedKind = DictionarySyncErrorKind.NETWORK_OFFLINE,
                        expectedRetryable = true,
                    ),
                    ErrorCase(
                        name = "Timeout SocketTimeoutException",
                        handler = { throw SocketTimeoutException("Read timed out") },
                        expectedKind = DictionarySyncErrorKind.TIMEOUT,
                        expectedRetryable = true,
                    ),
                    ErrorCase(
                        name = "Malformed remote JSON",
                        handler = {
                            HttpResponseData(
                                statusCode = 200,
                                body =
                                    """{"id":"g","files":{"flowmingo-dictionary.json":{"content":"{not-an-array"}}}"""
                                        .toByteArray(),
                            )
                        },
                        expectedKind = DictionarySyncErrorKind.INVALID_RESPONSE,
                        expectedRetryable = false,
                    ),
                )

            for ((idx, testCase) in cases.withIndex()) {
                openVault("err-$idx.sqlite").use { vault ->
                    vault.upsertDictionaryEntry(
                        DictionaryEntry(
                            id = "pending-$idx",
                            term = "KeepSafe$idx",
                            syncStatus = SyncStatus.PENDING_UPLOAD,
                        ),
                    )
                    val settings = InMemoryDictionarySyncSettingsStore(gistId = "gist-err")
                    val engine =
                        GitHubGistDictionarySyncEngine(
                            vault = vault,
                            httpClient = RecordingHttpClient { testCase.handler() },
                            tokenProvider = StaticTokenProvider("ghp_err"),
                            settingsStore = settings,
                        )

                    val outcome = engine.syncNow(isOnline = true)
                    assertTrue(outcome is DictionarySyncOutcome.Failed, "Case ${testCase.name} must fail")
                    val err = (outcome as DictionarySyncOutcome.Failed).error
                    assertEquals(testCase.expectedKind, err.kind, "Case ${testCase.name}")
                    assertEquals(testCase.expectedRetryable, err.isRetryable, "Case ${testCase.name}")

                    // Zero-loss guarantee: local pendingUpload entry must remain intact!
                    assertTrue(vault.hasPendingDictionarySync(), "Case ${testCase.name} must keep pendingUpload")
                    assertEquals(
                        SyncStatus.PENDING_UPLOAD,
                        vault.fetchDictionaryEntry("pending-$idx")?.syncStatus,
                    )
                }
            }
        }

    @Test
    fun `scheduled tick silently skips when offline, disabled, or token missing with zero HTTP calls`() =
        runTest {
            openVault().use { vault ->
                val client = RecordingHttpClient { error("Should never make HTTP calls") }

                val disabledEngine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_ok"),
                        settingsStore = InMemoryDictionarySyncSettingsStore(gistAutoSyncEnabled = false),
                    )
                assertEquals(
                    DictionarySyncOutcome.SkippedDisabled,
                    disabledEngine.runScheduledSyncTick(isOnline = true),
                )

                val offlineEngine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider("ghp_ok"),
                        settingsStore = InMemoryDictionarySyncSettingsStore(gistAutoSyncEnabled = true),
                    )
                assertEquals(DictionarySyncOutcome.SkippedOffline, offlineEngine.runScheduledSyncTick(isOnline = false))

                val noTokenEngine =
                    GitHubGistDictionarySyncEngine(
                        vault = vault,
                        httpClient = client,
                        tokenProvider = StaticTokenProvider(null),
                        settingsStore = InMemoryDictionarySyncSettingsStore(gistAutoSyncEnabled = true),
                    )
                assertEquals(DictionarySyncOutcome.SkippedNoToken, noTokenEngine.runScheduledSyncTick(isOnline = true))
                assertEquals(0, client.requests.size)
            }
        }

    private fun gistDetailPayload(
        id: String,
        entries: List<DictionaryEntry>,
    ): String {
        val entriesJson = json.encodeToString(entries)
        val escaped = json.encodeToString(entriesJson)
        val filename = GitHubGistDictionarySyncEngine.GIST_FILENAME
        return """{"id":"$id","public":false,"files":{"$filename":{"content":$escaped}}}"""
    }

    private data class ErrorCase(
        val name: String,
        val handler: suspend () -> HttpResponseData,
        val expectedKind: DictionarySyncErrorKind,
        val expectedRetryable: Boolean,
    )

    private class StaticTokenProvider(
        private val token: String?,
    ) : GistTokenProvider {
        override suspend fun currentGistToken(): String? = token
    }

    private class RecordingHttpClient(
        private val handler: suspend (HttpRequestData) -> HttpResponseData,
    ) : HttpClientAdapter {
        val requests: MutableList<HttpRequestData> = mutableListOf()

        override suspend fun send(request: HttpRequestData): HttpResponseData {
            requests.add(request)
            return handler(request)
        }
    }
}
