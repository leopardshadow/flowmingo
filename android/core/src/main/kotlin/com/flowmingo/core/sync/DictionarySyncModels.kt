package com.flowmingo.core.sync

import com.flowmingo.core.model.DictionaryEntry
import java.time.Instant

public enum class DictionarySyncErrorKind(
    public val isRetryable: Boolean,
    public val defaultUserMessage: String,
) {
    AUTH_INVALID(
        isRetryable = false,
        defaultUserMessage = "GitHub Token 無效或未勾選 gist 權限，請更新後重試。",
    ),
    GIST_NOT_FOUND(
        isRetryable = false,
        defaultUserMessage = "找不到指定的 Gist，請檢查 Gist ID 或清空以重新自動尋找／建立。",
    ),
    RATE_LIMITED(
        isRetryable = true,
        defaultUserMessage = "GitHub API 請求頻率受限，本機變更已保留，將於稍後自動重試。",
    ),
    SERVER_ERROR(
        isRetryable = true,
        defaultUserMessage = "GitHub 服務暫時異常，本機變更已保留，將於稍後自動重試。",
    ),
    NETWORK_OFFLINE(
        isRetryable = true,
        defaultUserMessage = "目前離線或無法連線至 GitHub，本機變更已保留，恢復連線後將自動同步。",
    ),
    TIMEOUT(
        isRetryable = true,
        defaultUserMessage = "GitHub Gist 同步逾時，本機變更已保留，將於稍後自動重試。",
    ),
    INVALID_RESPONSE(
        isRetryable = false,
        defaultUserMessage = "遠端 Gist 字典格式異常，已保留本機資料以避免覆寫。",
    ),
    UNKNOWN(
        isRetryable = true,
        defaultUserMessage = "字典同步發生未知錯誤，本機變更已保留，請稍後重試。",
    ),
}

public data class DictionarySyncError(
    val kind: DictionarySyncErrorKind,
    val message: String,
    val httpStatusCode: Int? = null,
) {
    public val isRetryable: Boolean
        get() = kind.isRetryable

    public val userFacingMessage: String
        get() = kind.defaultUserMessage
}

public data class DictionaryMergeResult(
    val mergedEntries: List<DictionaryEntry>,
    val shouldPushToRemote: Boolean,
    val shouldWriteLocal: Boolean,
) {
    public val activeEntries: List<DictionaryEntry>
        get() = mergedEntries.filter { it.deletedAt == null }
}

public sealed interface DictionarySyncOutcome {
    public data class Synced(
        val gistId: String,
        val activeEntryCount: Int,
        val totalEntryCount: Int,
        val pushedToRemote: Boolean,
        val createdNewGist: Boolean,
        val syncedAt: Instant,
    ) : DictionarySyncOutcome

    public data class NotModified(
        val gistId: String,
        val activeEntryCount: Int,
        val syncedAt: Instant,
    ) : DictionarySyncOutcome

    public data object SkippedNoToken : DictionarySyncOutcome

    public data object SkippedDisabled : DictionarySyncOutcome

    public data object SkippedOffline : DictionarySyncOutcome

    public data object SkippedInFlight : DictionarySyncOutcome

    public data class Failed(
        val error: DictionarySyncError,
    ) : DictionarySyncOutcome
}

public interface GistTokenProvider {
    public suspend fun currentGistToken(): String?
}

public interface DictionarySyncSettingsStore {
    public var gistId: String?
    public var gistAutoSyncEnabled: Boolean
    public var gistLastETag: String?
    public var gistLastSyncedAt: Instant?
}

public class InMemoryDictionarySyncSettingsStore(
    override var gistId: String? = null,
    override var gistAutoSyncEnabled: Boolean = true,
    override var gistLastETag: String? = null,
    override var gistLastSyncedAt: Instant? = null,
) : DictionarySyncSettingsStore
