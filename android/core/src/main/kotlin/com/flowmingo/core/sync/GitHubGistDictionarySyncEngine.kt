package com.flowmingo.core.sync

import com.flowmingo.core.coordinator.ClockProvider
import com.flowmingo.core.coordinator.SystemClockProvider
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.storage.RecordingVault
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.sync.Mutex
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.IOException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.time.Instant
import java.time.OffsetDateTime

/**
 * Private GitHub Gist cross-platform personal dictionary sync engine conforming to
 * `shared-spec/dictionary-sync.md` and `shared-spec/schemas/dictionary.schema.json`.
 */
@OptIn(ExperimentalSerializationApi::class)
public class GitHubGistDictionarySyncEngine(
    private val vault: RecordingVault,
    private val httpClient: HttpClientAdapter,
    private val tokenProvider: GistTokenProvider,
    private val settingsStore: DictionarySyncSettingsStore,
    private val clock: ClockProvider = SystemClockProvider(),
    private val apiBaseUrl: String = DEFAULT_API_BASE_URL,
    private val timeoutMillis: Long = DEFAULT_TIMEOUT_MILLIS,
) {
    private val syncMutex: Mutex = Mutex()

    private val prettyJson: Json =
        Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
            explicitNulls = false
        }

    private val apiJson: Json =
        Json {
            ignoreUnknownKeys = true
            explicitNulls = false
        }

    public suspend fun runScheduledSyncTick(isOnline: Boolean = true): DictionarySyncOutcome {
        if (!settingsStore.gistAutoSyncEnabled) {
            return DictionarySyncOutcome.SkippedDisabled
        }
        if (!isOnline) {
            return DictionarySyncOutcome.SkippedOffline
        }
        val token = tokenProvider.currentGistToken()?.trim().orEmpty()
        if (token.isEmpty()) {
            return DictionarySyncOutcome.SkippedNoToken
        }
        return syncWithToken(token)
    }

    public suspend fun syncNow(isOnline: Boolean = true): DictionarySyncOutcome {
        if (!isOnline) {
            return DictionarySyncOutcome.Failed(
                DictionarySyncError(
                    kind = DictionarySyncErrorKind.NETWORK_OFFLINE,
                    message = "Device is offline",
                ),
            )
        }
        val token = tokenProvider.currentGistToken()?.trim().orEmpty()
        if (token.isEmpty()) {
            return DictionarySyncOutcome.Failed(
                DictionarySyncError(
                    kind = DictionarySyncErrorKind.AUTH_INVALID,
                    message = "GitHub token is not configured",
                ),
            )
        }
        return syncWithToken(token)
    }

    private suspend fun syncWithToken(token: String): DictionarySyncOutcome {
        if (!syncMutex.tryLock()) {
            return DictionarySyncOutcome.SkippedInFlight
        }
        return try {
            executeSyncLocked(token)
        } catch (e: CancellationException) {
            if (e is TimeoutCancellationException) {
                DictionarySyncOutcome.Failed(mapTransportError(e))
            } else {
                throw e
            }
        } catch (e: GistSyncException) {
            DictionarySyncOutcome.Failed(e.error)
        } catch (t: Throwable) {
            DictionarySyncOutcome.Failed(mapTransportError(t))
        } finally {
            syncMutex.unlock()
        }
    }

    private suspend fun executeSyncLocked(token: String): DictionarySyncOutcome {
        val trimmedBase = apiBaseUrl.trimEnd('/')
        var gistId = settingsStore.gistId?.trim()?.takeIf { it.isNotEmpty() }

        // Step 1: Auto-discovery or auto-creation when no gistId is bound yet.
        if (gistId == null) {
            val discoveredId = discoverExistingGistId(trimmedBase, token)
            if (discoveredId != null) {
                gistId = discoveredId
                settingsStore.gistId = discoveredId
                settingsStore.gistLastETag = null
            } else {
                return createSecretGistWithLocalEntries(trimmedBase, token)
            }
        }

        // Step 2: Pull remote Gist (with conditional ETag when local has no pending edits).
        val hasLocalPending = vault.hasPendingDictionarySync()
        val lastETag = settingsStore.gistLastETag?.trim()?.takeIf { it.isNotEmpty() }
        val getHeaders =
            buildMap {
                putAll(defaultGitHubHeaders(token))
                if (!hasLocalPending && lastETag != null) {
                    put("If-None-Match", lastETag)
                }
            }

        val getResponse =
            sendOrThrow(
                HttpRequestData(
                    url = "$trimmedBase/gists/$gistId",
                    method = "GET",
                    headers = getHeaders,
                    timeoutMillis = timeoutMillis,
                ),
            )

        if (getResponse.statusCode == 304) {
            val now = clock.now()
            settingsStore.gistLastSyncedAt = now
            val activeCount = vault.fetchDictionaryEntries(enabledOnly = false).size
            return DictionarySyncOutcome.NotModified(
                gistId = gistId,
                activeEntryCount = activeCount,
                syncedAt = now,
            )
        }

        ensureSuccessStatus(getResponse)
        val getETag = getResponse.headerIgnoreCase("ETag")
        val gistDetail = decodeGistDetail(getResponse.body)
        val remoteEntries = extractRemoteEntries(gistDetail, token)

        // Step 3: Deterministic LWW two-way merge.
        val localEntries = vault.getAllDictionaryEntriesIncludingDeleted()
        val mergeResult = DictionarySyncMerger.merge(localEntries = localEntries, remoteEntries = remoteEntries)

        // Step 4: Single batch PATCH only when merged state differs from remote.
        var finalETag = getETag ?: lastETag
        if (mergeResult.shouldPushToRemote) {
            val patchBody =
                apiJson.encodeToString(
                    GistPatchRequest(
                        description = GIST_DESCRIPTION,
                        files =
                            mapOf(
                                GIST_FILENAME to
                                    GistFileContentPayload(
                                        content = prettyJson.encodeToString(mergeResult.mergedEntries),
                                    ),
                            ),
                    ),
                )
            val patchResponse =
                sendOrThrow(
                    HttpRequestData(
                        url = "$trimmedBase/gists/$gistId",
                        method = "PATCH",
                        headers = defaultGitHubHeaders(token) + ("Content-Type" to "application/json; charset=utf-8"),
                        body = patchBody.toByteArray(Charsets.UTF_8),
                        timeoutMillis = timeoutMillis,
                    ),
                )
            ensureSuccessStatus(patchResponse)
            finalETag = patchResponse.headerIgnoreCase("ETag") ?: finalETag
        }

        // Step 5: Persist merged entries locally (marking synced) and record sync metadata.
        if (mergeResult.shouldWriteLocal) {
            for (entry in mergeResult.mergedEntries) {
                vault.upsertDictionaryEntry(entry)
            }
        }

        val syncedAt = clock.now()
        settingsStore.gistId = gistId
        settingsStore.gistLastETag = finalETag
        settingsStore.gistLastSyncedAt = syncedAt

        return DictionarySyncOutcome.Synced(
            gistId = gistId,
            activeEntryCount = mergeResult.activeEntries.size,
            totalEntryCount = mergeResult.mergedEntries.size,
            pushedToRemote = mergeResult.shouldPushToRemote,
            createdNewGist = false,
            syncedAt = syncedAt,
        )
    }

    private suspend fun discoverExistingGistId(
        baseUrl: String,
        token: String,
    ): String? {
        val response =
            sendOrThrow(
                HttpRequestData(
                    url = "$baseUrl/gists?per_page=100",
                    method = "GET",
                    headers = defaultGitHubHeaders(token),
                    timeoutMillis = timeoutMillis,
                ),
            )
        ensureSuccessStatus(response)
        val gists =
            try {
                apiJson.decodeFromString<List<GistSummaryResponse>>(String(response.body, Charsets.UTF_8))
            } catch (e: Exception) {
                throw GistSyncException(
                    DictionarySyncError(
                        kind = DictionarySyncErrorKind.INVALID_RESPONSE,
                        message = "Failed to decode GitHub gists list: ${e.message}",
                    ),
                )
            }

        val matching = gists.filter { it.files.containsKey(GIST_FILENAME) && it.id.isNotBlank() }
        if (matching.isEmpty()) {
            return null
        }

        // Prioritize Secret Gists (public == false) first, then most recently updated.
        return matching
            .sortedWith(
                compareBy<GistSummaryResponse> { it.isPublic }
                    .thenByDescending { parseInstantOrEpoch(it.updatedAt) }
                    .thenBy { it.id },
            ).first()
            .id
    }

    private suspend fun createSecretGistWithLocalEntries(
        baseUrl: String,
        token: String,
    ): DictionarySyncOutcome.Synced {
        val localEntries = vault.getAllDictionaryEntriesIncludingDeleted()
        val mergeResult = DictionarySyncMerger.merge(localEntries = localEntries, remoteEntries = emptyList())
        val contentJson = prettyJson.encodeToString(mergeResult.mergedEntries)

        val createRequestBody =
            apiJson.encodeToString(
                GistCreateRequest(
                    description = GIST_DESCRIPTION,
                    isPublic = false,
                    files = mapOf(GIST_FILENAME to GistFileContentPayload(content = contentJson)),
                ),
            )

        val response =
            sendOrThrow(
                HttpRequestData(
                    url = "$baseUrl/gists",
                    method = "POST",
                    headers = defaultGitHubHeaders(token) + ("Content-Type" to "application/json; charset=utf-8"),
                    body = createRequestBody.toByteArray(Charsets.UTF_8),
                    timeoutMillis = timeoutMillis,
                ),
            )
        ensureSuccessStatus(response)

        val created = decodeGistDetail(response.body)
        if (created.id.isBlank()) {
            throw GistSyncException(
                DictionarySyncError(
                    kind = DictionarySyncErrorKind.INVALID_RESPONSE,
                    message = "Created Gist response missing id",
                ),
            )
        }

        for (entry in mergeResult.mergedEntries) {
            vault.upsertDictionaryEntry(entry)
        }

        val syncedAt = clock.now()
        settingsStore.gistId = created.id
        settingsStore.gistLastETag = response.headerIgnoreCase("ETag")
        settingsStore.gistLastSyncedAt = syncedAt

        return DictionarySyncOutcome.Synced(
            gistId = created.id,
            activeEntryCount = mergeResult.activeEntries.size,
            totalEntryCount = mergeResult.mergedEntries.size,
            pushedToRemote = true,
            createdNewGist = true,
            syncedAt = syncedAt,
        )
    }

    private suspend fun extractRemoteEntries(
        detail: GistDetailResponse,
        token: String,
    ): List<DictionaryEntry> {
        val file = detail.files[GIST_FILENAME] ?: return emptyList()
        val rawContent =
            if (file.truncated == true && !file.rawUrl.isNullOrBlank()) {
                val rawResponse =
                    sendOrThrow(
                        HttpRequestData(
                            url = file.rawUrl,
                            method = "GET",
                            headers = defaultGitHubHeaders(token),
                            timeoutMillis = timeoutMillis,
                        ),
                    )
                ensureSuccessStatus(rawResponse)
                String(rawResponse.body, Charsets.UTF_8)
            } else {
                file.content.orEmpty()
            }

        if (rawContent.isBlank()) {
            return emptyList()
        }

        return try {
            apiJson.decodeFromString<List<DictionaryEntry>>(rawContent)
        } catch (e: Exception) {
            throw GistSyncException(
                DictionarySyncError(
                    kind = DictionarySyncErrorKind.INVALID_RESPONSE,
                    message = "Failed to decode remote $GIST_FILENAME: ${e.message}",
                ),
            )
        }
    }

    private fun decodeGistDetail(body: ByteArray): GistDetailResponse =
        try {
            apiJson.decodeFromString<GistDetailResponse>(String(body, Charsets.UTF_8))
        } catch (e: Exception) {
            throw GistSyncException(
                DictionarySyncError(
                    kind = DictionarySyncErrorKind.INVALID_RESPONSE,
                    message = "Failed to decode GitHub Gist response: ${e.message}",
                ),
            )
        }

    private suspend fun sendOrThrow(request: HttpRequestData): HttpResponseData =
        try {
            httpClient.send(request)
        } catch (e: CancellationException) {
            if (e is TimeoutCancellationException) {
                throw GistSyncException(mapTransportError(e))
            }
            throw e
        } catch (t: Throwable) {
            throw GistSyncException(mapTransportError(t))
        }

    private fun ensureSuccessStatus(response: HttpResponseData) {
        if (response.statusCode in 200..299) {
            return
        }
        val bodyText = if (response.body.isEmpty()) null else String(response.body, Charsets.UTF_8)
        throw GistSyncException(mapHttpStatus(response.statusCode, response.headers, bodyText))
    }

    private fun defaultGitHubHeaders(token: String): Map<String, String> =
        mapOf(
            "Authorization" to "Bearer $token",
            "Accept" to "application/vnd.github+json",
            "X-GitHub-Api-Version" to GITHUB_API_VERSION,
            "User-Agent" to USER_AGENT,
        )

    private fun parseInstantOrEpoch(raw: String?): Instant {
        if (raw.isNullOrBlank()) {
            return Instant.EPOCH
        }
        return runCatching { OffsetDateTime.parse(raw).toInstant() }.getOrDefault(Instant.EPOCH)
    }

    private class GistSyncException(
        val error: DictionarySyncError,
    ) : Exception(error.message)

    public companion object {
        public const val GIST_FILENAME: String = "flowmingo-dictionary.json"
        public const val GIST_DESCRIPTION: String = "Flowmingo Personal Dictionary (Cross-Platform Sync)"
        public const val DEFAULT_API_BASE_URL: String = "https://api.github.com"
        public const val DEFAULT_TIMEOUT_MILLIS: Long = 20_000L
        public const val AUTO_SYNC_INTERVAL_MS: Long = 300_000L
        public const val GITHUB_API_VERSION: String = "2022-11-28"
        public const val USER_AGENT: String = "Flowmingo"

        public fun mapHttpStatus(
            statusCode: Int,
            headers: Map<String, String> = emptyMap(),
            responseBody: String? = null,
        ): DictionarySyncError {
            val snippet = responseBody?.take(240) ?: "HTTP $statusCode"
            val lowerBody = responseBody.orEmpty().lowercase()
            val rateRemaining =
                headers.entries
                    .firstOrNull { it.key.equals("X-RateLimit-Remaining", ignoreCase = true) }
                    ?.value
                    ?.trim()
            val hasRetryAfter =
                headers.keys.any { it.equals("Retry-After", ignoreCase = true) }

            val kind =
                when (statusCode) {
                    401 -> DictionarySyncErrorKind.AUTH_INVALID
                    403 ->
                        if (rateRemaining == "0" ||
                            hasRetryAfter ||
                            lowerBody.contains("rate limit") ||
                            lowerBody.contains("abuse")
                        ) {
                            DictionarySyncErrorKind.RATE_LIMITED
                        } else {
                            DictionarySyncErrorKind.AUTH_INVALID
                        }

                    404 -> DictionarySyncErrorKind.GIST_NOT_FOUND
                    429 -> DictionarySyncErrorKind.RATE_LIMITED
                    in 500..599 -> DictionarySyncErrorKind.SERVER_ERROR
                    else -> DictionarySyncErrorKind.UNKNOWN
                }

            return DictionarySyncError(
                kind = kind,
                message = snippet,
                httpStatusCode = statusCode,
            )
        }

        public fun mapTransportError(throwable: Throwable): DictionarySyncError {
            val message = throwable.message ?: throwable::class.simpleName ?: "Transport error"
            val kind =
                when (throwable) {
                    is SocketTimeoutException,
                    is TimeoutCancellationException,
                    -> DictionarySyncErrorKind.TIMEOUT

                    is UnknownHostException,
                    is ConnectException,
                    is NoRouteToHostException,
                    is SocketException,
                    -> DictionarySyncErrorKind.NETWORK_OFFLINE

                    is IOException -> {
                        val lower = message.lowercase()
                        if (lower.contains("timeout") || lower.contains("timed out")) {
                            DictionarySyncErrorKind.TIMEOUT
                        } else {
                            DictionarySyncErrorKind.NETWORK_OFFLINE
                        }
                    }

                    else -> DictionarySyncErrorKind.UNKNOWN
                }
            return DictionarySyncError(kind = kind, message = message)
        }
    }
}

@Serializable
private data class GistSummaryResponse(
    val id: String = "",
    @SerialName("public")
    val isPublic: Boolean = false,
    @SerialName("updated_at")
    val updatedAt: String? = null,
    val files: Map<String, GistFileSummaryResponse> = emptyMap(),
)

@Serializable
private data class GistFileSummaryResponse(
    val filename: String? = null,
)

@Serializable
private data class GistDetailResponse(
    val id: String = "",
    @SerialName("public")
    val isPublic: Boolean = false,
    val files: Map<String, GistFileDetailResponse> = emptyMap(),
)

@Serializable
private data class GistFileDetailResponse(
    val content: String? = null,
    val truncated: Boolean? = null,
    @SerialName("raw_url")
    val rawUrl: String? = null,
)

@Serializable
private data class GistCreateRequest(
    val description: String,
    @SerialName("public")
    val isPublic: Boolean,
    val files: Map<String, GistFileContentPayload>,
)

@Serializable
private data class GistPatchRequest(
    val description: String,
    val files: Map<String, GistFileContentPayload>,
)

@Serializable
private data class GistFileContentPayload(
    val content: String,
)
