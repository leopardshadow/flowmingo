package com.flowmingo.core.storage

import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.SyncStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.io.File
import java.sql.Connection
import java.sql.DriverManager
import java.sql.PreparedStatement
import java.sql.ResultSet
import java.sql.SQLException
import java.sql.Types
import java.time.Instant
import java.util.Locale

/**
 * Durable SQLite (WAL + synchronous=FULL) recording and personal dictionary vault backed by sqlite-jdbc.
 */
public class JdbcSQLiteRecordingVault(
    public val databaseFile: File,
    public val recordingsDirectory: File,
) : RecordingVault,
    AutoCloseable {
    private val mutex: Mutex = Mutex()
    private val connection: Connection
    private val json: Json = Json { ignoreUnknownKeys = true }

    init {
        try {
            databaseFile.parentFile?.mkdirs()
            recordingsDirectory.mkdirs()
        } catch (e: Exception) {
            throw VaultException.FileSystemError("Failed to create vault directories: ${e.message}", e)
        }

        connection =
            try {
                DriverManager.getConnection("jdbc:sqlite:${databaseFile.absolutePath}")
            } catch (e: SQLException) {
                throw VaultException.DatabaseOpenFailed("Failed to open SQLite database: ${e.message}", e)
            }

        try {
            configureDatabase(connection)
        } catch (e: Exception) {
            runCatching { connection.close() }
            throw e
        }
    }

    public suspend fun fetchPragmaInfo(): VaultPragmaInfo =
        mutex.withLock {
            val journalMode = querySingleString("PRAGMA journal_mode;")
            val synchronous = querySingleInt("PRAGMA synchronous;")
            VaultPragmaInfo(journalMode = journalMode, synchronous = synchronous)
        }

    override fun audioFile(relativePath: String): File = File(recordingsDirectory, relativePath)

    override suspend fun insertRecording(record: RecordingRecord) {
        mutex.withLock {
            insertRecordingLocked(record)
        }
    }

    override suspend fun updateRecording(record: RecordingRecord) {
        mutex.withLock {
            updateRecordingLocked(record)
        }
    }

    override suspend fun fetchRecording(id: String): RecordingRecord? =
        mutex.withLock {
            fetchRecordingLocked(id)
        }

    override suspend fun fetchRecordings(
        status: RecordingStatus?,
        searchQuery: String?,
        limit: Int?,
    ): List<RecordingRecord> =
        mutex.withLock {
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

            executeQuery(sql, { stmt ->
                bindings.forEachIndexed { index, value ->
                    stmt.setString(index + 1, value)
                }
            }) { rs ->
                val records = mutableListOf<RecordingRecord>()
                while (rs.next()) {
                    records.add(decodeRecording(rs))
                }
                records
            }
        }

    override suspend fun fetchRetryableRecordings(): List<RecordingRecord> =
        mutex.withLock {
            val sql = "SELECT $RECORDING_COLUMNS FROM recordings WHERE status = ? ORDER BY created_at ASC;"
            executeQuery(sql, { stmt ->
                stmt.setString(1, RecordingStatus.RETRYING_SCHEDULED.rawValue)
            }) { rs ->
                val records = mutableListOf<RecordingRecord>()
                while (rs.next()) {
                    records.add(decodeRecording(rs))
                }
                records
            }
        }

    override suspend fun deleteRecording(
        id: String,
        mode: AudioDeletionMode,
    ) {
        mutex.withLock {
            val record = fetchRecordingLocked(id) ?: throw VaultException.RecordNotFound(id)
            val relativePath = record.audioRelativePath

            // DB-First deletion: mutate SQLite before removing audio from disk so a DB failure
            // never leaves a surviving DB row pointing to a missing file.
            when (mode) {
                AudioDeletionMode.RECORD_AND_AUDIO -> {
                    executeUpdate("DELETE FROM recordings WHERE id = ?;") { stmt ->
                        stmt.setString(1, id)
                    }
                }

                AudioDeletionMode.AUDIO_ONLY -> {
                    val updated =
                        record.copy(
                            audioRelativePath = null,
                            audioFormat = null,
                            audioSizeBytes = 0L,
                            updatedAt = Instant.now(),
                        )
                    updateRecordingLocked(updated)
                }
            }

            relativePath?.let { path ->
                removeFileIfPresent(audioFile(path))
            }
        }
    }

    override suspend fun swapAudioFile(
        recordingId: String,
        newRelativePath: String,
        newFormat: AudioFormat,
    ): RecordingRecord =
        mutex.withLock {
            val record = fetchRecordingLocked(recordingId) ?: throw VaultException.RecordNotFound(recordingId)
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
            updateRecordingLocked(updated)

            if (oldRelativePath != null && oldRelativePath != newRelativePath) {
                removeFileIfPresent(audioFile(oldRelativePath))
            }
            updated
        }

    override suspend fun performCrashRecovery(now: Instant): CrashRecoveryReport =
        mutex.withLock {
            val rescuedIds = mutableListOf<String>()
            val corruptedIds = mutableListOf<String>()

            val stuckRecords = fetchStuckRecordsLocked()
            for (record in stuckRecords) {
                val relativePath = record.audioRelativePath
                if (relativePath == null) {
                    val corrupted = markCorrupted(record, now)
                    updateRecordingLocked(corrupted)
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
                        updateRecordingLocked(rescued)
                        rescuedIds.add(record.id)
                    } else {
                        val corrupted = markCorrupted(record, now)
                        updateRecordingLocked(corrupted)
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
                        updateRecordingLocked(rescued)
                        rescuedIds.add(record.id)
                    } else {
                        val corrupted = markCorrupted(record, now)
                        updateRecordingLocked(corrupted)
                        corruptedIds.add(record.id)
                    }
                }
            }

            val orphanIds = discoverOrphanAudioFilesLocked(now)
            CrashRecoveryReport(
                rescuedRecordingIds = rescuedIds,
                corruptedRecordingIds = corruptedIds,
                orphanRecordingIds = orphanIds,
            )
        }

    override suspend fun upsertDictionaryEntry(entry: DictionaryEntry) {
        mutex.withLock {
            val normalizedId = entry.id.trim().lowercase(Locale.ROOT)
            executeUpdate("DELETE FROM dictionary_entries WHERE LOWER(id) = ? AND id != ?;") { stmt ->
                stmt.setString(1, normalizedId)
                stmt.setString(2, normalizedId)
            }
            val sql =
                """
                INSERT INTO dictionary_entries (
                    id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                ON CONFLICT(id) DO UPDATE SET
                    term = excluded.term,
                    hints = excluded.hints,
                    note = excluded.note,
                    enabled = excluded.enabled,
                    created_at = excluded.created_at,
                    updated_at = excluded.updated_at,
                    deleted_at = excluded.deleted_at,
                    sync_status = excluded.sync_status;
                """.trimIndent()
            executeUpdate(sql) { stmt ->
                stmt.setString(1, normalizedId)
                stmt.setString(2, entry.term)
                stmt.setString(3, json.encodeToString(entry.hints))
                setOptionalString(stmt, 4, entry.note)
                stmt.setInt(5, if (entry.enabled) 1 else 0)
                stmt.setLong(6, entry.createdAt.toEpochMilli())
                stmt.setLong(7, entry.updatedAt.toEpochMilli())
                setOptionalLong(stmt, 8, entry.deletedAt?.toEpochMilli())
                stmt.setString(9, entry.syncStatus.rawValue)
            }
        }
    }

    override suspend fun fetchDictionaryEntry(id: String): DictionaryEntry? =
        mutex.withLock {
            val normalizedId = id.trim().lowercase(Locale.ROOT)
            val sql =
                """
                SELECT $DICTIONARY_COLUMNS
                FROM dictionary_entries WHERE LOWER(id) = ? AND deleted_at IS NULL LIMIT 1;
                """.trimIndent()
            executeQuery(sql, { stmt -> stmt.setString(1, normalizedId) }) { rs ->
                if (rs.next()) decodeDictionaryEntry(rs) else null
            }
        }

    override suspend fun fetchDictionaryEntries(enabledOnly: Boolean): List<DictionaryEntry> =
        mutex.withLock {
            val sql =
                buildString {
                    append("SELECT ").append(DICTIONARY_COLUMNS).append(" FROM dictionary_entries")
                    append(" WHERE deleted_at IS NULL")
                    if (enabledOnly) {
                        append(" AND enabled = 1")
                    }
                    append(" ORDER BY created_at ASC;")
                }
            executeQuery(sql, {}) { rs ->
                val entries = mutableListOf<DictionaryEntry>()
                while (rs.next()) {
                    entries.add(decodeDictionaryEntry(rs))
                }
                entries
            }
        }

    override suspend fun deleteDictionaryEntry(id: String) {
        mutex.withLock {
            val normalizedId = id.trim().lowercase(Locale.ROOT)
            val nowMs = Instant.now().toEpochMilli()
            val sql =
                """
                UPDATE dictionary_entries
                SET deleted_at = ?, updated_at = ?, enabled = 0, sync_status = ?
                WHERE LOWER(id) = ?;
                """.trimIndent()
            executeUpdate(sql) { stmt ->
                stmt.setLong(1, nowMs)
                stmt.setLong(2, nowMs)
                stmt.setString(3, SyncStatus.PENDING_UPLOAD.rawValue)
                stmt.setString(4, normalizedId)
            }
        }
    }

    override suspend fun getAllDictionaryEntriesIncludingDeleted(): List<DictionaryEntry> =
        mutex.withLock {
            val sql = "SELECT $DICTIONARY_COLUMNS FROM dictionary_entries ORDER BY created_at ASC;"
            executeQuery(sql, {}) { rs ->
                val entries = mutableListOf<DictionaryEntry>()
                while (rs.next()) {
                    entries.add(decodeDictionaryEntry(rs))
                }
                entries
            }
        }

    override suspend fun hasPendingDictionarySync(): Boolean =
        mutex.withLock {
            val sql = "SELECT 1 FROM dictionary_entries WHERE sync_status != ? LIMIT 1;"
            executeQuery(sql, { stmt -> stmt.setString(1, SyncStatus.SYNCED.rawValue) }) { rs ->
                rs.next()
            }
        }

    override fun close() {
        runCatching { connection.close() }
    }

    private fun insertRecordingLocked(record: RecordingRecord) {
        val sql =
            """
            INSERT INTO recordings ($RECORDING_COLUMNS)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);
            """.trimIndent()
        executeUpdate(sql) { stmt ->
            bindRecordingForInsert(record, stmt)
        }
    }

    private fun updateRecordingLocked(record: RecordingRecord) {
        val sql =
            """
            UPDATE recordings SET
                created_at = ?, updated_at = ?, status = ?, audio_relative_path = ?,
                audio_format = ?, audio_size_bytes = ?, duration_seconds = ?,
                raw_transcript = ?, polished_text = ?, detected_languages = ?,
                error_kind = ?, error_message = ?, retry_count = ?, next_retry_at = ?,
                mic_device_name = ?, target_app_bundle_id = ?, provider_id = ?,
                latency_ms = ?, sync_status = ?
            WHERE id = ?;
            """.trimIndent()
        executeUpdate(sql) { stmt ->
            bindRecordingForUpdate(record, stmt)
        }
    }

    private fun fetchRecordingLocked(id: String): RecordingRecord? {
        val sql = "SELECT $RECORDING_COLUMNS FROM recordings WHERE id = ? LIMIT 1;"
        return executeQuery(sql, { stmt -> stmt.setString(1, id) }) { rs ->
            if (rs.next()) decodeRecording(rs) else null
        }
    }

    private fun fetchStuckRecordsLocked(): List<RecordingRecord> {
        val sql =
            """
            SELECT $RECORDING_COLUMNS FROM recordings
            WHERE status IN (?, ?, ?)
            ORDER BY created_at ASC;
            """.trimIndent()
        return executeQuery(sql, { stmt ->
            stmt.setString(1, RecordingStatus.RECORDING.rawValue)
            stmt.setString(2, RecordingStatus.RECORDED_PENDING.rawValue)
            stmt.setString(3, RecordingStatus.TRANSCRIBING.rawValue)
        }) { rs ->
            val records = mutableListOf<RecordingRecord>()
            while (rs.next()) {
                records.add(decodeRecording(rs))
            }
            records
        }
    }

    private fun discoverOrphanAudioFilesLocked(now: Instant): List<String> {
        val registeredPaths = fetchAllAudioPathsLocked()
        val registeredIds = fetchAllRecordingIdsLocked()
        val files = recordingsDirectory.listFiles()?.sortedBy { it.name }.orEmpty()

        val orphanIds = mutableListOf<String>()
        for (file in files) {
            if (!file.isFile || file.name.startsWith(".")) {
                continue
            }
            val relativePath = file.name
            if (relativePath.endsWith(".tmp", ignoreCase = true) || relativePath.contains(".tmp.", ignoreCase = true)) {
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
            insertRecordingLocked(record)
            orphanIds.add(record.id)
        }
        return orphanIds
    }

    private fun fetchAllAudioPathsLocked(): Set<String> {
        val sql = "SELECT audio_relative_path FROM recordings WHERE audio_relative_path IS NOT NULL;"
        return executeQuery(sql, {}) { rs ->
            val paths = mutableSetOf<String>()
            while (rs.next()) {
                rs.getString(1)?.let { paths.add(it) }
            }
            paths
        }
    }

    private fun fetchAllRecordingIdsLocked(): Set<String> {
        val sql = "SELECT id FROM recordings;"
        return executeQuery(sql, {}) { rs ->
            val ids = mutableSetOf<String>()
            while (rs.next()) {
                val id = rs.getString(1)?.lowercase().orEmpty()
                if (id.isNotEmpty()) {
                    ids.add(id)
                }
            }
            ids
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

    private fun bindRecordingForInsert(
        record: RecordingRecord,
        stmt: PreparedStatement,
    ) {
        stmt.setString(1, record.id)
        bindRecordingFields(record, stmt, startIndex = 2)
    }

    private fun bindRecordingForUpdate(
        record: RecordingRecord,
        stmt: PreparedStatement,
    ) {
        bindRecordingFields(record, stmt, startIndex = 1)
        stmt.setString(20, record.id)
    }

    private fun bindRecordingFields(
        record: RecordingRecord,
        stmt: PreparedStatement,
        startIndex: Int,
    ) {
        var i = startIndex
        stmt.setLong(i++, record.createdAt.toEpochMilli())
        stmt.setLong(i++, record.updatedAt.toEpochMilli())
        stmt.setString(i++, record.status.rawValue)
        setOptionalString(stmt, i++, record.audioRelativePath)
        setOptionalString(stmt, i++, record.audioFormat?.rawValue)
        stmt.setLong(i++, record.audioSizeBytes)
        stmt.setDouble(i++, record.durationSeconds)
        setOptionalString(stmt, i++, record.rawTranscript)
        setOptionalString(stmt, i++, record.polishedText)
        stmt.setString(i++, json.encodeToString(record.detectedLanguages))
        setOptionalString(stmt, i++, record.errorKind?.rawValue)
        setOptionalString(stmt, i++, record.errorMessage)
        stmt.setInt(i++, record.retryCount)
        setOptionalLong(stmt, i++, record.nextRetryAt?.toEpochMilli())
        setOptionalString(stmt, i++, record.micDeviceName)
        setOptionalString(stmt, i++, record.targetAppBundleId)
        setOptionalString(stmt, i++, record.providerId)
        setOptionalInt(stmt, i++, record.latencyMs)
        stmt.setString(i, record.syncStatus.rawValue)
    }

    private fun decodeRecording(rs: ResultSet): RecordingRecord {
        val id = rs.getString(1)
        val createdAt = Instant.ofEpochMilli(rs.getLong(2))
        val updatedAt = Instant.ofEpochMilli(rs.getLong(3))
        val status = RecordingStatus.fromRawValue(rs.getString(4)) ?: RecordingStatus.FAILED_ACTION_REQUIRED
        val audioRelativePath = rs.getString(5)
        val audioFormat = rs.getString(6)?.let(AudioFormat::fromRawValue)
        val audioSizeBytes = rs.getLong(7)
        val durationSeconds = rs.getDouble(8)
        val rawTranscript = rs.getString(9)
        val polishedText = rs.getString(10)
        val detectedLanguages = decodeStringList(rs.getString(11))
        val errorKind = rs.getString(12)?.let(TranscriptionErrorKind::fromRawValue)
        val errorMessage = rs.getString(13)
        val retryCount = rs.getInt(14)
        val nextRetryAt = getOptionalLong(rs, 15)?.let(Instant::ofEpochMilli)
        val micDeviceName = rs.getString(16)
        val targetAppBundleId = rs.getString(17)
        val providerId = rs.getString(18)
        val latencyMs = getOptionalInt(rs, 19)
        val syncStatus = SyncStatus.fromRawValue(rs.getString(20)) ?: SyncStatus.LOCAL_ONLY

        return RecordingRecord(
            id = id,
            createdAt = createdAt,
            updatedAt = updatedAt,
            status = status,
            audioRelativePath = audioRelativePath,
            audioFormat = audioFormat,
            audioSizeBytes = audioSizeBytes,
            durationSeconds = durationSeconds,
            rawTranscript = rawTranscript,
            polishedText = polishedText,
            detectedLanguages = detectedLanguages,
            errorKind = errorKind,
            errorMessage = errorMessage,
            retryCount = retryCount,
            nextRetryAt = nextRetryAt,
            micDeviceName = micDeviceName,
            targetAppBundleId = targetAppBundleId,
            providerId = providerId,
            latencyMs = latencyMs,
            syncStatus = syncStatus,
        )
    }

    private fun decodeDictionaryEntry(rs: ResultSet): DictionaryEntry =
        DictionaryEntry(
            id = rs.getString(1),
            term = rs.getString(2),
            hints = decodeStringList(rs.getString(3)),
            note = rs.getString(4),
            enabled = rs.getInt(5) != 0,
            createdAt = Instant.ofEpochMilli(rs.getLong(6)),
            updatedAt = Instant.ofEpochMilli(rs.getLong(7)),
            deletedAt = getOptionalLong(rs, 8)?.let(Instant::ofEpochMilli),
            syncStatus = SyncStatus.fromRawValue(rs.getString(9)) ?: SyncStatus.LOCAL_ONLY,
        )

    private fun decodeStringList(raw: String?): List<String> {
        if (raw.isNullOrBlank()) {
            return emptyList()
        }
        return runCatching { json.decodeFromString<List<String>>(raw) }.getOrDefault(emptyList())
    }

    private fun configureDatabase(conn: Connection) {
        try {
            conn.createStatement().use { stmt ->
                for (sql in SETUP_STATEMENTS) {
                    stmt.execute(sql)
                }
            }
            ensureDictionaryDeletedAtColumn(conn)
        } catch (e: SQLException) {
            throw VaultException.StatementFailed("SQLite schema/PRAGMA setup failed: ${e.message}", e)
        }
    }

    private fun ensureDictionaryDeletedAtColumn(conn: Connection) {
        var hasDeletedAt = false
        conn.createStatement().use { stmt ->
            stmt.executeQuery("PRAGMA table_info(dictionary_entries);").use { rs ->
                while (rs.next()) {
                    if (rs.getString("name").equals("deleted_at", ignoreCase = true)) {
                        hasDeletedAt = true
                        break
                    }
                }
            }
            if (!hasDeletedAt) {
                stmt.execute("ALTER TABLE dictionary_entries ADD COLUMN deleted_at INTEGER;")
            }
        }
    }

    private fun executeUpdate(
        sql: String,
        bind: (PreparedStatement) -> Unit,
    ) {
        try {
            connection.prepareStatement(sql).use { stmt ->
                bind(stmt)
                stmt.executeUpdate()
            }
        } catch (e: SQLException) {
            throw VaultException.StatementFailed("SQLite update failed: ${e.message}", e)
        }
    }

    private fun <T> executeQuery(
        sql: String,
        bind: (PreparedStatement) -> Unit,
        mapper: (ResultSet) -> T,
    ): T {
        try {
            connection.prepareStatement(sql).use { stmt ->
                bind(stmt)
                stmt.executeQuery().use { rs ->
                    return mapper(rs)
                }
            }
        } catch (e: SQLException) {
            throw VaultException.StatementFailed("SQLite query failed: ${e.message}", e)
        }
    }

    private fun querySingleString(sql: String): String =
        executeQuery(sql, {}) { rs ->
            if (!rs.next()) {
                throw VaultException.StatementFailed("Expected single row for $sql")
            }
            rs.getString(1).orEmpty()
        }

    private fun querySingleInt(sql: String): Int =
        executeQuery(sql, {}) { rs ->
            if (!rs.next()) {
                throw VaultException.StatementFailed("Expected single row for $sql")
            }
            rs.getInt(1)
        }

    private fun setOptionalString(
        stmt: PreparedStatement,
        index: Int,
        value: String?,
    ) {
        if (value != null) {
            stmt.setString(index, value)
        } else {
            stmt.setNull(index, Types.VARCHAR)
        }
    }

    private fun setOptionalLong(
        stmt: PreparedStatement,
        index: Int,
        value: Long?,
    ) {
        if (value != null) {
            stmt.setLong(index, value)
        } else {
            stmt.setNull(index, Types.BIGINT)
        }
    }

    private fun setOptionalInt(
        stmt: PreparedStatement,
        index: Int,
        value: Int?,
    ) {
        if (value != null) {
            stmt.setInt(index, value)
        } else {
            stmt.setNull(index, Types.INTEGER)
        }
    }

    private fun getOptionalLong(
        rs: ResultSet,
        index: Int,
    ): Long? {
        val value = rs.getLong(index)
        return if (rs.wasNull()) null else value
    }

    private fun getOptionalInt(
        rs: ResultSet,
        index: Int,
    ): Int? {
        val value = rs.getInt(index)
        return if (rs.wasNull()) null else value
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

    public companion object {
        private const val RECORDING_COLUMNS: String =
            "id, created_at, updated_at, status, audio_relative_path, audio_format, " +
                "audio_size_bytes, duration_seconds, raw_transcript, polished_text, " +
                "detected_languages, error_kind, error_message, retry_count, next_retry_at, " +
                "mic_device_name, target_app_bundle_id, provider_id, latency_ms, sync_status"

        private const val DICTIONARY_COLUMNS: String =
            "id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status"

        private val SETUP_STATEMENTS: List<String> =
            listOf(
                "PRAGMA journal_mode = WAL;",
                "PRAGMA synchronous = FULL;",
                "PRAGMA foreign_keys = ON;",
                "PRAGMA busy_timeout = 5000;",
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
