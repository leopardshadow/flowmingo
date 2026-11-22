package com.flowmingo.core.storage

import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import java.io.File
import java.time.Instant

public data class CrashRecoveryReport(
    val rescuedRecordingIds: List<String> = emptyList(),
    val corruptedRecordingIds: List<String> = emptyList(),
    val orphanRecordingIds: List<String> = emptyList(),
)

public data class VaultPragmaInfo(
    val journalMode: String,
    val synchronous: Int,
)

public sealed class VaultException(
    message: String,
    cause: Throwable? = null,
) : Exception(message, cause) {
    public class DatabaseOpenFailed(
        message: String,
        cause: Throwable? = null,
    ) : VaultException(message, cause)

    public class StatementFailed(
        message: String,
        cause: Throwable? = null,
    ) : VaultException(message, cause)

    public class RecordNotFound(
        public val recordId: String,
    ) : VaultException("Recording not found: $recordId")

    public class InvalidAudioReplacement(
        message: String,
    ) : VaultException(message)

    public class FileSystemError(
        message: String,
        cause: Throwable? = null,
    ) : VaultException(message, cause)
}

public interface RecordingVault {
    public fun audioFile(relativePath: String): File

    public suspend fun insertRecording(record: RecordingRecord)

    public suspend fun updateRecording(record: RecordingRecord)

    public suspend fun fetchRecording(id: String): RecordingRecord?

    public suspend fun fetchRecordings(
        status: RecordingStatus? = null,
        searchQuery: String? = null,
        limit: Int? = null,
    ): List<RecordingRecord>

    public suspend fun fetchRetryableRecordings(): List<RecordingRecord>

    public suspend fun deleteRecording(
        id: String,
        mode: AudioDeletionMode,
    )

    public suspend fun swapAudioFile(
        recordingId: String,
        newRelativePath: String,
        newFormat: AudioFormat,
    ): RecordingRecord

    public suspend fun performCrashRecovery(now: Instant = Instant.now()): CrashRecoveryReport

    public suspend fun upsertDictionaryEntry(entry: DictionaryEntry)

    public suspend fun fetchDictionaryEntry(id: String): DictionaryEntry?

    public suspend fun fetchDictionaryEntries(enabledOnly: Boolean = false): List<DictionaryEntry>

    public suspend fun deleteDictionaryEntry(id: String)

    public suspend fun getAllDictionaryEntriesIncludingDeleted(): List<DictionaryEntry>

    public suspend fun hasPendingDictionarySync(): Boolean
}
