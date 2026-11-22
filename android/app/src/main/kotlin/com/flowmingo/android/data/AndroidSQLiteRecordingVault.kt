package com.flowmingo.android.data

import android.content.ContentValues
import android.content.Context
import android.database.Cursor
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import android.os.Build
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.SyncStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.storage.CrashRecoveryReport
import com.flowmingo.core.storage.RecordingVault
import com.flowmingo.core.storage.VaultException
import com.flowmingo.core.storage.VaultPragmaInfo
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.File
import java.time.Instant
import java.util.Locale

public data class StorageSummary(
    val totalRecordings: Int,
    val completedWithAudioCount: Int,
    val totalAudioBytes: Long,
)

/**
 * Android native SQLite (WAL + synchronous=FULL) implementation of [RecordingVault].
 */
public class AndroidSQLiteRecordingVault(
    context: Context,
    public val databaseFile: File,
    public val recordingsDirectory: File,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
) : RecordingVault,
    AutoCloseable {
    private val mutex: Mutex = Mutex()
    private val json: Json = Json { ignoreUnknownKeys = true }
    private val helper: VaultOpenHelper

    init {
        try {
            databaseFile.parentFile?.mkdirs()
            recordingsDirectory.mkdirs()
        } catch (e: Exception) {
            throw VaultException.FileSystemError("Failed to create Android vault directories: ${e.message}", e)
        }

        helper = VaultOpenHelper(context.applicationContext, databaseFile.absolutePath)
        try {
            // Trigger database open & PRAGMA configuration eagerly to fail fast on I/O errors.
            helper.writableDatabase
        } catch (e: Exception) {
            runCatching { helper.close() }
            throw VaultException.DatabaseOpenFailed("Failed to open Android SQLite database: ${e.message}", e)
        }
    }

    public suspend fun fetchPragmaInfo(): VaultPragmaInfo =
        withLockedIo { db ->
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                db.beginTransaction()
                try {
                    val journalMode = querySingleString(db, "PRAGMA journal_mode;")
                    val synchronous = querySingleInt(db, "PRAGMA synchronous;")
                    VaultPragmaInfo(journalMode = journalMode, synchronous = synchronous)
                } finally {
                    db.endTransaction()
                }
            } else {
                val journalMode = querySingleString(db, "PRAGMA journal_mode;")
                val synchronous = querySingleInt(db, "PRAGMA synchronous;")
                VaultPragmaInfo(journalMode = journalMode, synchronous = synchronous)
            }
        }

    public suspend fun computeStorageSummary(): StorageSummary =
        withLockedIo { db ->
            val totalCount = querySingleInt(db, "SELECT COUNT(*) FROM recordings;")
            val completedWithAudio =
                querySingleInt(
                    db,
                    "SELECT COUNT(*) FROM recordings " +
                        "WHERE status = '${RecordingStatus.COMPLETED.rawValue}' " +
                        "AND audio_relative_path IS NOT NULL;",
                )
            val diskBytes =
                recordingsDirectory
                    .listFiles()
                    ?.asSequence()
                    ?.filter { it.isFile }
                    ?.sumOf { it.length() }
                    ?: 0L
            StorageSummary(
                totalRecordings = totalCount,
                completedWithAudioCount = completedWithAudio,
                totalAudioBytes = diskBytes,
            )
        }

    public suspend fun deleteCompletedAudioFiles(): Int =
        withLockedIo { db ->
            val completed =
                fetchRecordingsLocked(
                    db = db,
                    status = RecordingStatus.COMPLETED,
                    searchQuery = null,
                    limit = null,
                )
            var cleanedCount = 0
            for (record in completed) {
                val relativePath = record.audioRelativePath ?: continue
                val updated =
                    record.copy(
                        audioRelativePath = null,
                        audioFormat = null,
                        audioSizeBytes = 0L,
                        updatedAt = Instant.now(),
                    )
                // S1: Mutate SQLite row first before removing disk audio file.
                updateRecordingLocked(db, updated)
                removeFileIfPresent(audioFile(relativePath))
                cleanedCount++
            }
            cleanedCount
        }

    override fun audioFile(relativePath: String): File = File(recordingsDirectory, relativePath)

    override suspend fun insertRecording(record: RecordingRecord) {
        withLockedIo { db ->
            insertRecordingLocked(db, record)
        }
    }

    override suspend fun updateRecording(record: RecordingRecord) {
        withLockedIo { db ->
            updateRecordingLocked(db, record)
        }
    }

    override suspend fun fetchRecording(id: String): RecordingRecord? =
        withLockedIo { db ->
            fetchRecordingLocked(db, id)
        }

    override suspend fun fetchRecordings(
        status: RecordingStatus?,
        searchQuery: String?,
        limit: Int?,
    ): List<RecordingRecord> =
        withLockedIo { db ->
            fetchRecordingsLocked(db, status = status, searchQuery = searchQuery, limit = limit)
        }

    override suspend fun fetchRetryableRecordings(): List<RecordingRecord> =
        withLockedIo { db ->
            val sql = "SELECT $RECORDING_COLUMNS FROM recordings WHERE status = ? ORDER BY created_at ASC;"
            db.rawQuery(sql, arrayOf(RecordingStatus.RETRYING_SCHEDULED.rawValue)).use { cursor ->
                buildList {
                    while (cursor.moveToNext()) {
                        add(decodeRecording(cursor))
                    }
                }
            }
        }

    override suspend fun deleteRecording(
        id: String,
        mode: AudioDeletionMode,
    ) {
        withLockedIo { db ->
            val record = fetchRecordingLocked(db, id) ?: throw VaultException.RecordNotFound(id)

            // S1: Mutate/delete SQLite row first before removing the audio file from disk.
            when (mode) {
                AudioDeletionMode.RECORD_AND_AUDIO -> {
                    db.delete(TABLE_RECORDINGS, "id = ?", arrayOf(id))
                }

                AudioDeletionMode.AUDIO_ONLY -> {
                    val updated =
                        record.copy(
                            audioRelativePath = null,
                            audioFormat = null,
                            audioSizeBytes = 0L,
                            updatedAt = Instant.now(),
                        )
                    updateRecordingLocked(db, updated)
                }
            }

            record.audioRelativePath?.let { relativePath ->
                removeFileIfPresent(audioFile(relativePath))
            }
        }
    }

    override suspend fun swapAudioFile(
        recordingId: String,
        newRelativePath: String,
        newFormat: AudioFormat,
    ): RecordingRecord =
        withLockedIo { db ->
            val record = fetchRecordingLocked(db, recordingId) ?: throw VaultException.RecordNotFound(recordingId)
            val newFile = audioFile(newRelativePath)
            if (!newFile.exists() || !newFile.isFile || newFile.length() <= 0L) {
                throw VaultException.InvalidAudioReplacement(
                    "Replacement audio file is missing or empty at $newRelativePath",
                )
            }

            val oldRelativePath = record.audioRelativePath
            val updated =
                record.copy(
                    audioRelativePath = newRelativePath,
                    audioFormat = newFormat,
                    audioSizeBytes = newFile.length(),
                    updatedAt = Instant.now(),
                )
            updateRecordingLocked(db, updated)

            if (oldRelativePath != null && oldRelativePath != newRelativePath) {
                removeFileIfPresent(audioFile(oldRelativePath))
            }
            updated
        }

    override suspend fun performCrashRecovery(now: Instant): CrashRecoveryReport =
        withLockedIo { db ->
            val rescuedIds = mutableListOf<String>()
            val corruptedIds = mutableListOf<String>()

            val stuckRecords = fetchStuckRecordsLocked(db)
            for (record in stuckRecords) {
                val relativePath = record.audioRelativePath
                if (relativePath == null) {
                    updateRecordingLocked(db, markCorrupted(record, now))
                    corruptedIds.add(record.id)
                    continue
                }

                val file = audioFile(relativePath)
                val isWav =
                    record.audioFormat == AudioFormat.WAV ||
                        relativePath.endsWith(".wav", ignoreCase = true)

                if (isWav) {
                    val wavInfo = WavFileHelper.finalizeOrRepairHeader(file)
                    if (wavInfo != null && wavInfo.dataSizeBytes > 0L) {
                        val repairedDuration =
                            if (record.durationSeconds > 0.0) record.durationSeconds else wavInfo.durationSeconds
                        val rescued =
                            record.copy(
                                status = RecordingStatus.RETRYING_SCHEDULED,
                                audioSizeBytes = file.length(),
                                durationSeconds = repairedDuration,
                                errorKind = null,
                                errorMessage = "Recovered after unexpected termination",
                                nextRetryAt = now,
                                updatedAt = now,
                            )
                        updateRecordingLocked(db, rescued)
                        rescuedIds.add(record.id)
                    } else {
                        updateRecordingLocked(db, markCorrupted(record, now))
                        corruptedIds.add(record.id)
                    }
                } else {
                    val validSize = fileSizeIfPresent(file)
                    if (validSize != null && validSize > 0L) {
                        val rescued =
                            record.copy(
                                status = RecordingStatus.RETRYING_SCHEDULED,
                                audioSizeBytes = validSize,
                                errorKind = null,
                                errorMessage = "Recovered after unexpected termination",
                                nextRetryAt = now,
                                updatedAt = now,
                            )
                        updateRecordingLocked(db, rescued)
                        rescuedIds.add(record.id)
                    } else {
                        updateRecordingLocked(db, markCorrupted(record, now))
                        corruptedIds.add(record.id)
                    }
                }
            }

            val orphanIds = discoverOrphanAudioFilesLocked(db, now)
            CrashRecoveryReport(
                rescuedRecordingIds = rescuedIds,
                corruptedRecordingIds = corruptedIds,
                orphanRecordingIds = orphanIds,
            )
        }

    override suspend fun upsertDictionaryEntry(entry: DictionaryEntry) {
        withLockedIo { db ->
            val normalizedId = entry.id.trim().lowercase(Locale.ROOT)
            db.delete(TABLE_DICTIONARY, "LOWER(id) = ? AND id != ?", arrayOf(normalizedId, normalizedId))
            val values =
                ContentValues().apply {
                    put("id", normalizedId)
                    put("term", entry.term)
                    put("hints", json.encodeToString(entry.hints))
                    putOptionalString("note", entry.note)
                    put("enabled", if (entry.enabled) 1 else 0)
                    put("created_at", entry.createdAt.toEpochMilli())
                    put("updated_at", entry.updatedAt.toEpochMilli())
                    putOptionalLong("deleted_at", entry.deletedAt?.toEpochMilli())
                    put("sync_status", entry.syncStatus.rawValue)
                }
            val result = db.insertWithOnConflict(TABLE_DICTIONARY, null, values, SQLiteDatabase.CONFLICT_REPLACE)
            if (result == -1L) {
                throw VaultException.StatementFailed("Failed to upsert dictionary entry $normalizedId")
            }
        }
    }

    override suspend fun fetchDictionaryEntry(id: String): DictionaryEntry? =
        withLockedIo { db ->
            val normalizedId = id.trim().lowercase(Locale.ROOT)
            val sql =
                """
                SELECT $DICTIONARY_COLUMNS
                FROM dictionary_entries WHERE LOWER(id) = ? AND deleted_at IS NULL LIMIT 1;
                """.trimIndent()
            db.rawQuery(sql, arrayOf(normalizedId)).use { cursor ->
                if (cursor.moveToFirst()) decodeDictionaryEntry(cursor) else null
            }
        }

    override suspend fun fetchDictionaryEntries(enabledOnly: Boolean): List<DictionaryEntry> =
        withLockedIo { db ->
            val sql =
                buildString {
                    append("SELECT ").append(DICTIONARY_COLUMNS).append(" FROM dictionary_entries")
                    append(" WHERE deleted_at IS NULL")
                    if (enabledOnly) {
                        append(" AND enabled = 1")
                    }
                    append(" ORDER BY created_at ASC;")
                }
            db.rawQuery(sql, null).use { cursor ->
                buildList {
                    while (cursor.moveToNext()) {
                        add(decodeDictionaryEntry(cursor))
                    }
                }
            }
        }

    override suspend fun deleteDictionaryEntry(id: String) {
        withLockedIo { db ->
            val normalizedId = id.trim().lowercase(Locale.ROOT)
            val nowMs = Instant.now().toEpochMilli()
            val values =
                ContentValues().apply {
                    put("deleted_at", nowMs)
                    put("updated_at", nowMs)
                    put("enabled", 0)
                    put("sync_status", SyncStatus.PENDING_UPLOAD.rawValue)
                }
            db.update(TABLE_DICTIONARY, values, "LOWER(id) = ?", arrayOf(normalizedId))
        }
    }

    override suspend fun getAllDictionaryEntriesIncludingDeleted(): List<DictionaryEntry> =
        withLockedIo { db ->
            val sql = "SELECT $DICTIONARY_COLUMNS FROM dictionary_entries ORDER BY created_at ASC;"
            db.rawQuery(sql, null).use { cursor ->
                buildList {
                    while (cursor.moveToNext()) {
                        add(decodeDictionaryEntry(cursor))
                    }
                }
            }
        }

    override suspend fun hasPendingDictionarySync(): Boolean =
        withLockedIo { db ->
            val sql = "SELECT 1 FROM dictionary_entries WHERE sync_status != ? LIMIT 1;"
            db.rawQuery(sql, arrayOf(SyncStatus.SYNCED.rawValue)).use { cursor ->
                cursor.moveToFirst()
            }
        }

    override fun close() {
        runCatching { helper.close() }
    }

    private suspend fun <T> withLockedIo(block: (SQLiteDatabase) -> T): T =
        withContext(ioDispatcher) {
            mutex.withLock {
                try {
                    block(helper.writableDatabase)
                } catch (e: VaultException) {
                    throw e
                } catch (e: Exception) {
                    throw VaultException.StatementFailed("Android SQLite operation failed: ${e.message}", e)
                }
            }
        }

    private fun insertRecordingLocked(
        db: SQLiteDatabase,
        record: RecordingRecord,
    ) {
        val values = toRecordingContentValues(record, includeId = true)
        val rowId = db.insertOrThrow(TABLE_RECORDINGS, null, values)
        if (rowId == -1L) {
            throw VaultException.StatementFailed("Failed to insert recording ${record.id}")
        }
    }

    private fun updateRecordingLocked(
        db: SQLiteDatabase,
        record: RecordingRecord,
    ) {
        val values = toRecordingContentValues(record, includeId = false)
        db.update(TABLE_RECORDINGS, values, "id = ?", arrayOf(record.id))
    }

    private fun fetchRecordingLocked(
        db: SQLiteDatabase,
        id: String,
    ): RecordingRecord? {
        val sql = "SELECT $RECORDING_COLUMNS FROM recordings WHERE id = ? LIMIT 1;"
        return db.rawQuery(sql, arrayOf(id)).use { cursor ->
            if (cursor.moveToFirst()) decodeRecording(cursor) else null
        }
    }

    private fun fetchRecordingsLocked(
        db: SQLiteDatabase,
        status: RecordingStatus?,
        searchQuery: String?,
        limit: Int?,
    ): List<RecordingRecord> {
        val clauses = mutableListOf<String>()
        val bindings = mutableListOf<String>()

        if (status != null) {
            clauses.add("status = ?")
            bindings.add(status.rawValue)
        }

        val trimmedQuery = searchQuery?.trim().orEmpty()
        if (trimmedQuery.isNotEmpty()) {
            clauses.add(
                "(LOWER(COALESCE(polished_text, '')) LIKE LOWER(?)" +
                    " OR LOWER(COALESCE(raw_transcript, '')) LIKE LOWER(?))",
            )
            val pattern = "%$trimmedQuery%"
            bindings.add(pattern)
            bindings.add(pattern)
        }

        val sql =
            buildString {
                append("SELECT ").append(RECORDING_COLUMNS).append(" FROM recordings")
                if (clauses.isNotEmpty()) {
                    append(" WHERE ").append(clauses.joinToString(" AND "))
                }
                append(" ORDER BY created_at DESC")
                if (limit != null) {
                    append(" LIMIT ").append(limit.coerceAtLeast(0))
                }
                append(';')
            }

        return db.rawQuery(sql, bindings.toTypedArray()).use { cursor ->
            buildList {
                while (cursor.moveToNext()) {
                    add(decodeRecording(cursor))
                }
            }
        }
    }

    private fun fetchStuckRecordsLocked(db: SQLiteDatabase): List<RecordingRecord> {
        val sql =
            """
            SELECT $RECORDING_COLUMNS FROM recordings
            WHERE status IN (?, ?, ?)
            ORDER BY created_at ASC;
            """.trimIndent()
        val args =
            arrayOf(
                RecordingStatus.RECORDING.rawValue,
                RecordingStatus.RECORDED_PENDING.rawValue,
                RecordingStatus.TRANSCRIBING.rawValue,
            )
        return db.rawQuery(sql, args).use { cursor ->
            buildList {
                while (cursor.moveToNext()) {
                    add(decodeRecording(cursor))
                }
            }
        }
    }

    private fun discoverOrphanAudioFilesLocked(
        db: SQLiteDatabase,
        now: Instant,
    ): List<String> {
        val registeredPaths = fetchAllAudioPathsLocked(db)
        val registeredIds = fetchAllRecordingIdsLocked(db)
        val files = recordingsDirectory.listFiles()?.sortedBy { it.name }.orEmpty()

        val orphanIds = mutableListOf<String>()
        for (file in files) {
            if (!file.isFile || file.name.startsWith(".")) {
                continue
            }
            val relativePath = file.name
            if (relativePath.endsWith(".tmp", ignoreCase = true) ||
                relativePath.contains(".tmp.", ignoreCase = true)
            ) {
                continue
            }
            val format = AudioFormat.fromRawValue(file.extension) ?: continue
            if (registeredPaths.contains(relativePath)) {
                continue
            }
            val stem = file.nameWithoutExtension.lowercase()
            if (registeredIds.contains(stem)) {
                continue
            }

            val repairedDuration: Double
            if (format == AudioFormat.WAV) {
                val wavInfo = WavFileHelper.finalizeOrRepairHeader(file) ?: continue
                if (wavInfo.dataSizeBytes <= 0L) {
                    continue
                }
                repairedDuration = wavInfo.durationSeconds
            } else {
                if (file.length() <= 0L) {
                    continue
                }
                repairedDuration = 0.0
            }

            val record =
                RecordingRecord(
                    createdAt = now,
                    updatedAt = now,
                    status = RecordingStatus.RETRYING_SCHEDULED,
                    audioRelativePath = relativePath,
                    audioFormat = format,
                    audioSizeBytes = file.length(),
                    durationSeconds = repairedDuration,
                    errorMessage = "Recovered orphan audio file from disk",
                    nextRetryAt = now,
                )
            insertRecordingLocked(db, record)
            orphanIds.add(record.id)
        }
        return orphanIds
    }

    private fun fetchAllAudioPathsLocked(db: SQLiteDatabase): Set<String> {
        val sql = "SELECT audio_relative_path FROM recordings WHERE audio_relative_path IS NOT NULL;"
        return db.rawQuery(sql, null).use { cursor ->
            buildSet {
                while (cursor.moveToNext()) {
                    cursor.getString(0)?.let { add(it) }
                }
            }
        }
    }

    private fun fetchAllRecordingIdsLocked(db: SQLiteDatabase): Set<String> {
        val sql = "SELECT id FROM recordings;"
        return db.rawQuery(sql, null).use { cursor ->
            buildSet {
                while (cursor.moveToNext()) {
                    val id = cursor.getString(0)?.lowercase().orEmpty()
                    if (id.isNotEmpty()) {
                        add(id)
                    }
                }
            }
        }
    }

    private fun markCorrupted(
        record: RecordingRecord,
        now: Instant,
    ): RecordingRecord =
        record.copy(
            status = RecordingStatus.FAILED_ACTION_REQUIRED,
            audioSizeBytes = 0L,
            errorKind = TranscriptionErrorKind.AUDIO_CORRUPTED,
            errorMessage = "Audio file missing, empty, or corrupted after crash",
            nextRetryAt = null,
            updatedAt = now,
        )

    private fun toRecordingContentValues(
        record: RecordingRecord,
        includeId: Boolean,
    ): ContentValues =
        ContentValues().apply {
            if (includeId) {
                put("id", record.id)
            }
            put("created_at", record.createdAt.toEpochMilli())
            put("updated_at", record.updatedAt.toEpochMilli())
            put("status", record.status.rawValue)
            putOptionalString("audio_relative_path", record.audioRelativePath)
            putOptionalString("audio_format", record.audioFormat?.rawValue)
            put("audio_size_bytes", record.audioSizeBytes)
            put("duration_seconds", record.durationSeconds)
            putOptionalString("raw_transcript", record.rawTranscript)
            putOptionalString("polished_text", record.polishedText)
            put("detected_languages", json.encodeToString(record.detectedLanguages))
            putOptionalString("error_kind", record.errorKind?.rawValue)
            putOptionalString("error_message", record.errorMessage)
            put("retry_count", record.retryCount)
            putOptionalLong("next_retry_at", record.nextRetryAt?.toEpochMilli())
            putOptionalString("mic_device_name", record.micDeviceName)
            putOptionalString("target_app_bundle_id", record.targetAppBundleId)
            putOptionalString("provider_id", record.providerId)
            putOptionalInt("latency_ms", record.latencyMs)
            put("sync_status", record.syncStatus.rawValue)
        }

    private fun decodeRecording(cursor: Cursor): RecordingRecord =
        RecordingRecord(
            id = cursor.getString(0),
            createdAt = Instant.ofEpochMilli(cursor.getLong(1)),
            updatedAt = Instant.ofEpochMilli(cursor.getLong(2)),
            status = RecordingStatus.fromRawValue(cursor.getString(3)) ?: RecordingStatus.FAILED_ACTION_REQUIRED,
            audioRelativePath = cursor.getOptionalString(4),
            audioFormat = cursor.getOptionalString(5)?.let(AudioFormat::fromRawValue),
            audioSizeBytes = cursor.getLong(6),
            durationSeconds = cursor.getDouble(7),
            rawTranscript = cursor.getOptionalString(8),
            polishedText = cursor.getOptionalString(9),
            detectedLanguages = decodeStringList(cursor.getOptionalString(10)),
            errorKind = cursor.getOptionalString(11)?.let(TranscriptionErrorKind::fromRawValue),
            errorMessage = cursor.getOptionalString(12),
            retryCount = cursor.getInt(13),
            nextRetryAt = cursor.getOptionalLong(14)?.let(Instant::ofEpochMilli),
            micDeviceName = cursor.getOptionalString(15),
            targetAppBundleId = cursor.getOptionalString(16),
            providerId = cursor.getOptionalString(17),
            latencyMs = cursor.getOptionalInt(18),
            syncStatus = SyncStatus.fromRawValue(cursor.getString(19)) ?: SyncStatus.LOCAL_ONLY,
        )

    private fun decodeDictionaryEntry(cursor: Cursor): DictionaryEntry =
        DictionaryEntry(
            id = cursor.getString(0),
            term = cursor.getString(1),
            hints = decodeStringList(cursor.getOptionalString(2)),
            note = cursor.getOptionalString(3),
            enabled = cursor.getInt(4) != 0,
            createdAt = Instant.ofEpochMilli(cursor.getLong(5)),
            updatedAt = Instant.ofEpochMilli(cursor.getLong(6)),
            deletedAt = cursor.getOptionalLong(7)?.let(Instant::ofEpochMilli),
            syncStatus = SyncStatus.fromRawValue(cursor.getString(8)) ?: SyncStatus.LOCAL_ONLY,
        )

    private fun decodeStringList(raw: String?): List<String> {
        if (raw.isNullOrBlank()) {
            return emptyList()
        }
        return runCatching { json.decodeFromString<List<String>>(raw) }.getOrDefault(emptyList())
    }

    private fun querySingleString(
        db: SQLiteDatabase,
        sql: String,
    ): String =
        db.rawQuery(sql, null).use { cursor ->
            if (!cursor.moveToFirst()) {
                throw VaultException.StatementFailed("Expected single row for $sql")
            }
            cursor.getString(0).orEmpty()
        }

    private fun querySingleInt(
        db: SQLiteDatabase,
        sql: String,
    ): Int =
        db.rawQuery(sql, null).use { cursor ->
            if (!cursor.moveToFirst()) {
                throw VaultException.StatementFailed("Expected single row for $sql")
            }
            cursor.getInt(0)
        }

    private fun fileSizeIfPresent(file: File): Long? = if (file.exists() && file.isFile) file.length() else null

    private fun removeFileIfPresent(file: File) {
        if (!file.exists()) {
            return
        }
        if (!file.delete()) {
            throw VaultException.FileSystemError("Failed to delete file: ${file.absolutePath}")
        }
    }

    private class VaultOpenHelper(
        context: Context,
        dbPath: String,
    ) : SQLiteOpenHelper(context, dbPath, null, DATABASE_VERSION) {
        init {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                setOpenParams(
                    SQLiteDatabase.OpenParams
                        .Builder()
                        .setJournalMode("WAL")
                        .setSynchronousMode("FULL")
                        .build(),
                )
            } else {
                setWriteAheadLoggingEnabled(true)
            }
        }

        override fun onConfigure(db: SQLiteDatabase) {
            super.onConfigure(db)
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                db.enableWriteAheadLogging()
            }
            db.setForeignKeyConstraintsEnabled(true)
            db.execSQL("PRAGMA synchronous = FULL;")
            db.rawQuery("PRAGMA busy_timeout = 5000;", null).use { it.moveToFirst() }
        }

        override fun onCreate(db: SQLiteDatabase) {
            for (statement in SCHEMA_STATEMENTS) {
                db.execSQL(statement)
            }
            ensureDictionaryDeletedAtColumn(db)
        }

        override fun onUpgrade(
            db: SQLiteDatabase,
            oldVersion: Int,
            newVersion: Int,
        ) {
            for (statement in SCHEMA_STATEMENTS) {
                db.execSQL(statement)
            }
            ensureDictionaryDeletedAtColumn(db)
        }

        override fun onOpen(db: SQLiteDatabase) {
            super.onOpen(db)
            if (!db.isReadOnly) {
                ensureDictionaryDeletedAtColumn(db)
            }
        }

        private fun ensureDictionaryDeletedAtColumn(db: SQLiteDatabase) {
            var hasDeletedAt = false
            db.rawQuery("PRAGMA table_info($TABLE_DICTIONARY);", null).use { cursor ->
                val nameIndex = cursor.getColumnIndex("name")
                while (cursor.moveToNext()) {
                    val colName = if (nameIndex >= 0) cursor.getString(nameIndex) else cursor.getString(1)
                    if (colName.equals("deleted_at", ignoreCase = true)) {
                        hasDeletedAt = true
                        break
                    }
                }
            }
            if (!hasDeletedAt) {
                db.execSQL("ALTER TABLE $TABLE_DICTIONARY ADD COLUMN deleted_at INTEGER;")
            }
        }
    }

    public companion object {
        private const val DATABASE_VERSION: Int = 2
        private const val TABLE_RECORDINGS: String = "recordings"
        private const val TABLE_DICTIONARY: String = "dictionary_entries"

        private const val RECORDING_COLUMNS: String =
            "id, created_at, updated_at, status, audio_relative_path, audio_format, " +
                "audio_size_bytes, duration_seconds, raw_transcript, polished_text, " +
                "detected_languages, error_kind, error_message, retry_count, next_retry_at, " +
                "mic_device_name, target_app_bundle_id, provider_id, latency_ms, sync_status"

        private const val DICTIONARY_COLUMNS: String =
            "id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status"

        private val SCHEMA_STATEMENTS: List<String> =
            listOf(
                """
                CREATE TABLE IF NOT EXISTS recordings (
                    id TEXT PRIMARY KEY NOT NULL,
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    audio_relative_path TEXT,
                    audio_format TEXT,
                    audio_size_bytes INTEGER NOT NULL DEFAULT 0,
                    duration_seconds REAL NOT NULL DEFAULT 0,
                    raw_transcript TEXT,
                    polished_text TEXT,
                    detected_languages TEXT NOT NULL DEFAULT '[]',
                    error_kind TEXT,
                    error_message TEXT,
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    next_retry_at INTEGER,
                    mic_device_name TEXT,
                    target_app_bundle_id TEXT,
                    provider_id TEXT,
                    latency_ms INTEGER,
                    sync_status TEXT NOT NULL DEFAULT 'localOnly'
                );
                """.trimIndent(),
                "CREATE INDEX IF NOT EXISTS idx_recordings_created_at ON recordings(created_at DESC);",
                "CREATE INDEX IF NOT EXISTS idx_recordings_status ON recordings(status);",
                """
                CREATE TABLE IF NOT EXISTS dictionary_entries (
                    id TEXT PRIMARY KEY NOT NULL,
                    term TEXT NOT NULL,
                    hints TEXT NOT NULL DEFAULT '[]',
                    note TEXT,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    deleted_at INTEGER,
                    sync_status TEXT NOT NULL DEFAULT 'localOnly'
                );
                """.trimIndent(),
            )
    }
}

private fun ContentValues.putOptionalString(
    key: String,
    value: String?,
) {
    if (value != null) put(key, value) else putNull(key)
}

private fun ContentValues.putOptionalLong(
    key: String,
    value: Long?,
) {
    if (value != null) put(key, value) else putNull(key)
}

private fun ContentValues.putOptionalInt(
    key: String,
    value: Int?,
) {
    if (value != null) put(key, value) else putNull(key)
}

private fun Cursor.getOptionalString(index: Int): String? = if (isNull(index)) null else getString(index)

private fun Cursor.getOptionalLong(index: Int): Long? = if (isNull(index)) null else getLong(index)

private fun Cursor.getOptionalInt(index: Int): Int? = if (isNull(index)) null else getInt(index)
