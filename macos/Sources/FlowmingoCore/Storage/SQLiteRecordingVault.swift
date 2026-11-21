import CSQLite
import Foundation

/// Durable SQLite (WAL + synchronous=FULL) recording & personal dictionary vault.
public actor SQLiteRecordingVault: RecordingVaulting {
    nonisolated public let databaseURL: URL
    nonisolated public let recordingsDirectoryURL: URL

    private let connection: SQLiteConnectionHandle

    private static let recordingColumns = """
        id, created_at, updated_at, status, audio_relative_path, audio_format,
        audio_size_bytes, duration_seconds, raw_transcript, polished_text,
        detected_languages, error_kind, error_message, retry_count, next_retry_at,
        mic_device_name, target_app_bundle_id, provider_id, latency_ms, sync_status
        """

    public init(databaseURL: URL, recordingsDirectoryURL: URL) throws {
        self.databaseURL = databaseURL
        self.recordingsDirectoryURL = recordingsDirectoryURL

        let fileManager = FileManager.default
        do {
            try fileManager.createDirectory(
                at: databaseURL.deletingLastPathComponent(),
                withIntermediateDirectories: true
            )
            try fileManager.createDirectory(
                at: recordingsDirectoryURL,
                withIntermediateDirectories: true
            )
        } catch {
            throw VaultError.fileSystemError(error.localizedDescription)
        }

        var handle: OpaquePointer?
        let flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX
        let openResult = sqlite3_open_v2(databaseURL.path, &handle, flags, nil)
        guard openResult == SQLITE_OK, let openedDB = handle else {
            let message = handle.flatMap { String(cString: sqlite3_errmsg($0)) } ?? "Unknown SQLite open error"
            if let handle {
                sqlite3_close(handle)
            }
            throw VaultError.databaseOpenFailed(message)
        }

        self.connection = SQLiteConnectionHandle(pointer: openedDB)
        try Self.configureDatabase(openedDB)
    }

    public func pragmaInfo() throws -> VaultPragmaInfo {
        let journalMode = try querySingleString("PRAGMA journal_mode;")
        let synchronous = try querySingleInt("PRAGMA synchronous;")
        return VaultPragmaInfo(journalMode: journalMode, synchronous: synchronous)
    }

    public func audioFileURL(for relativePath: String) -> URL {
        recordingsDirectoryURL.appendingPathComponent(relativePath)
    }

    public func insertRecording(_ record: RecordingRecord) throws {
        let sql = """
            INSERT INTO recordings (\(Self.recordingColumns))
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);
            """
        try withStatement(sql) { stmt in
            SQLiteRowMapper.bindRecording(record, to: stmt)
            try stepDone(stmt)
        }
    }

    public func updateRecording(_ record: RecordingRecord) throws {
        let sql = """
            UPDATE recordings SET
                created_at = ?2, updated_at = ?3, status = ?4, audio_relative_path = ?5,
                audio_format = ?6, audio_size_bytes = ?7, duration_seconds = ?8,
                raw_transcript = ?9, polished_text = ?10, detected_languages = ?11,
                error_kind = ?12, error_message = ?13, retry_count = ?14, next_retry_at = ?15,
                mic_device_name = ?16, target_app_bundle_id = ?17, provider_id = ?18,
                latency_ms = ?19, sync_status = ?20
            WHERE id = ?1;
            """
        try withStatement(sql) { stmt in
            SQLiteRowMapper.bindRecording(record, to: stmt)
            try stepDone(stmt)
        }
    }

    public func fetchRecording(id: UUID) throws -> RecordingRecord? {
        let sql = "SELECT \(Self.recordingColumns) FROM recordings WHERE id = ?1 LIMIT 1;"
        return try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: id.uuidString)
            guard sqlite3_step(stmt) == SQLITE_ROW else {
                return nil
            }
            return SQLiteRowMapper.decodeRecording(from: stmt)
        }
    }

    public func fetchRecordings(
        status: RecordingStatus? = nil,
        searchQuery: String? = nil,
        limit: Int? = nil
    ) throws -> [RecordingRecord] {
        var clauses: [String] = []
        var textBindings: [String] = []

        if let status {
            clauses.append("status = ?")
            textBindings.append(status.rawValue)
        }

        if let query = searchQuery?.trimmingCharacters(in: .whitespacesAndNewlines), !query.isEmpty {
            let searchClause = "(LOWER(COALESCE(polished_text, '')) LIKE LOWER(?)"
                + " OR LOWER(COALESCE(raw_transcript, '')) LIKE LOWER(?))"
            clauses.append(searchClause)
            let pattern = "%\(query)%"
            textBindings.append(pattern)
            textBindings.append(pattern)
        }

        var sql = "SELECT \(Self.recordingColumns) FROM recordings"
        if !clauses.isEmpty {
            sql += " WHERE " + clauses.joined(separator: " AND ")
        }
        sql += " ORDER BY created_at DESC"
        if let limit {
            sql += " LIMIT \(max(0, limit))"
        }
        sql += ";"

        return try withStatement(sql) { stmt in
            for (offset, value) in textBindings.enumerated() {
                SQLiteBinder.bindText(stmt, index: Int32(offset + 1), value: value)
            }
            var records: [RecordingRecord] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                records.append(SQLiteRowMapper.decodeRecording(from: stmt))
            }
            return records
        }
    }

    public func fetchRetryableRecordings() throws -> [RecordingRecord] {
        let sql = """
            SELECT \(Self.recordingColumns) FROM recordings
            WHERE status = ?1
            ORDER BY created_at ASC;
            """
        return try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: RecordingStatus.retryingScheduled.rawValue)
            var records: [RecordingRecord] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                records.append(SQLiteRowMapper.decodeRecording(from: stmt))
            }
            return records
        }
    }

    public func deleteRecording(id: UUID, mode: AudioDeletionMode) throws {
        guard var record = try fetchRecording(id: id) else {
            throw VaultError.recordNotFound(id)
        }

        if let relativePath = record.audioRelativePath {
            let fileURL = audioFileURL(for: relativePath)
            try removeFileIfPresent(at: fileURL)
        }

        switch mode {
        case .deleteRecordAndAudio:
            try withStatement("DELETE FROM recordings WHERE id = ?1;") { stmt in
                SQLiteBinder.bindText(stmt, index: 1, value: id.uuidString)
                try stepDone(stmt)
            }
        case .deleteAudioOnly:
            record.audioRelativePath = nil
            record.audioFormat = nil
            record.audioSizeBytes = 0
            record.updatedAt = Date()
            try updateRecording(record)
        }
    }

    public func batchDeleteAudioOnly(ids: [UUID]) throws -> Int {
        var count = 0
        for id in ids where try fetchRecording(id: id) != nil {
            try deleteRecording(id: id, mode: .deleteAudioOnly)
            count += 1
        }
        return count
    }

    public func batchDeleteRecordings(ids: [UUID]) throws -> Int {
        var count = 0
        for id in ids where try fetchRecording(id: id) != nil {
            try deleteRecording(id: id, mode: .deleteRecordAndAudio)
            count += 1
        }
        return count
    }

    public func swapAudioFile(
        recordingId: UUID,
        newRelativePath: String,
        newFormat: AudioFormat
    ) throws -> RecordingRecord {
        guard var record = try fetchRecording(id: recordingId) else {
            throw VaultError.recordNotFound(recordingId)
        }

        let newFileURL = audioFileURL(for: newRelativePath)
        guard let newSize = fileSizeBytesIfExists(at: newFileURL), newSize > 0 else {
            throw VaultError.invalidAudioReplacement(
                "Replacement audio file is missing or empty at \(newRelativePath)"
            )
        }

        let oldRelativePath = record.audioRelativePath
        record.audioRelativePath = newRelativePath
        record.audioFormat = newFormat
        record.audioSizeBytes = newSize
        record.updatedAt = Date()
        try updateRecording(record)

        if let oldRelativePath, oldRelativePath != newRelativePath {
            try removeFileIfPresent(at: audioFileURL(for: oldRelativePath))
        }
        return record
    }

    public func performCrashRecovery(now: Date = Date()) throws -> CrashRecoveryReport {
        var rescuedIds: [UUID] = []
        var corruptedIds: [UUID] = []

        let stuckRecords = try fetchStuckRecords()
        for var record in stuckRecords {
            let validSize = record.audioRelativePath.flatMap { fileSizeBytesIfExists(at: audioFileURL(for: $0)) }
            if let validSize, validSize > 0 {
                record.status = .retryingScheduled
                record.audioSizeBytes = validSize
                record.errorKind = nil
                record.errorMessage = "Recovered after unexpected termination"
                record.nextRetryAt = now
                record.updatedAt = now
                try updateRecording(record)
                rescuedIds.append(record.id)
            } else {
                record.status = .failedActionRequired
                record.audioSizeBytes = 0
                record.errorKind = .audioCorrupted
                record.errorMessage = "Audio file missing or empty after crash"
                record.nextRetryAt = nil
                record.updatedAt = now
                try updateRecording(record)
                corruptedIds.append(record.id)
            }
        }

        let orphanIds = try discoverOrphanAudioFiles(now: now)
        return CrashRecoveryReport(
            rescuedRecordingIds: rescuedIds,
            corruptedRecordingIds: corruptedIds,
            orphanRecordingIds: orphanIds
        )
    }

    public func upsertDictionaryEntry(_ entry: DictionaryEntry) throws {
        let sql = """
            INSERT INTO dictionary_entries (
                id, term, hints, note, enabled, created_at, updated_at, sync_status
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
            ON CONFLICT(id) DO UPDATE SET
                term = excluded.term,
                hints = excluded.hints,
                note = excluded.note,
                enabled = excluded.enabled,
                updated_at = excluded.updated_at,
                sync_status = excluded.sync_status;
            """
        try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: entry.id.uuidString)
            SQLiteBinder.bindText(stmt, index: 2, value: entry.term)
            SQLiteBinder.bindText(stmt, index: 3, value: SQLiteBinder.encodeStringArray(entry.hints))
            SQLiteBinder.bindOptionalText(stmt, index: 4, value: entry.note)
            sqlite3_bind_int64(stmt, 5, entry.enabled ? 1 : 0)
            sqlite3_bind_double(stmt, 6, entry.createdAt.timeIntervalSince1970)
            sqlite3_bind_double(stmt, 7, entry.updatedAt.timeIntervalSince1970)
            SQLiteBinder.bindText(stmt, index: 8, value: entry.syncStatus.rawValue)
            try stepDone(stmt)
        }
    }

    public func fetchDictionaryEntry(id: UUID) throws -> DictionaryEntry? {
        let sql = """
            SELECT id, term, hints, note, enabled, created_at, updated_at, sync_status
            FROM dictionary_entries WHERE id = ?1 LIMIT 1;
            """
        return try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: id.uuidString)
            guard sqlite3_step(stmt) == SQLITE_ROW else {
                return nil
            }
            return SQLiteRowMapper.decodeDictionaryEntry(from: stmt)
        }
    }

    public func fetchDictionaryEntries(enabledOnly: Bool = false) throws -> [DictionaryEntry] {
        var sql = "SELECT id, term, hints, note, enabled, created_at, updated_at, sync_status FROM dictionary_entries"
        if enabledOnly {
            sql += " WHERE enabled = 1"
        }
        sql += " ORDER BY created_at ASC;"

        return try withStatement(sql) { stmt in
            var entries: [DictionaryEntry] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                entries.append(SQLiteRowMapper.decodeDictionaryEntry(from: stmt))
            }
            return entries
        }
    }

    public func deleteDictionaryEntry(id: UUID) throws {
        try withStatement("DELETE FROM dictionary_entries WHERE id = ?1;") { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: id.uuidString)
            try stepDone(stmt)
        }
    }
}

private extension SQLiteRecordingVault {
    static func configureDatabase(_ db: OpaquePointer) throws {
        for sql in SQLiteSchema.setupStatements {
            var errorPointer: UnsafeMutablePointer<CChar>?
            let result = sqlite3_exec(db, sql, nil, nil, &errorPointer)
            if result != SQLITE_OK {
                let message = errorPointer.map { String(cString: $0) } ?? "SQLite execution failed"
                sqlite3_free(errorPointer)
                throw VaultError.statementFailed(message)
            }
        }
    }

    func fetchStuckRecords() throws -> [RecordingRecord] {
        let sql = """
            SELECT \(Self.recordingColumns) FROM recordings
            WHERE status IN (?1, ?2, ?3)
            ORDER BY created_at ASC;
            """
        return try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: RecordingStatus.recording.rawValue)
            SQLiteBinder.bindText(stmt, index: 2, value: RecordingStatus.recordedPending.rawValue)
            SQLiteBinder.bindText(stmt, index: 3, value: RecordingStatus.transcribing.rawValue)
            var records: [RecordingRecord] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                records.append(SQLiteRowMapper.decodeRecording(from: stmt))
            }
            return records
        }
    }

    func discoverOrphanAudioFiles(now: Date) throws -> [UUID] {
        let registeredPaths = try fetchAllAudioPaths()
        let registeredIDs = try fetchAllRecordingIDs()
        let fileManager = FileManager.default
        let items: [URL]
        do {
            items = try fileManager.contentsOfDirectory(
                at: recordingsDirectoryURL,
                includingPropertiesForKeys: [.isRegularFileKey, .fileSizeKey],
                options: [.skipsHiddenFiles]
            )
        } catch {
            throw VaultError.fileSystemError(error.localizedDescription)
        }

        var orphanIds: [UUID] = []
        for url in items {
            let relativePath = url.lastPathComponent
            if relativePath.hasSuffix(".tmp") || relativePath.contains(".tmp.") {
                continue
            }
            let ext = url.pathExtension.lowercased()
            guard let format = AudioFormat(rawValue: ext), format == .caf || format == .m4a else {
                continue
            }
            guard !registeredPaths.contains(relativePath) else {
                continue
            }
            let stem = url.deletingPathExtension().lastPathComponent.lowercased()
            if registeredIDs.contains(stem) {
                continue
            }
            guard let size = fileSizeBytesIfExists(at: url), size > 0 else {
                continue
            }
            let record = RecordingRecord(
                createdAt: now,
                updatedAt: now,
                status: .retryingScheduled,
                audioRelativePath: relativePath,
                audioFormat: format,
                audioSizeBytes: size,
                errorMessage: "Recovered orphan audio file from disk",
                nextRetryAt: now
            )
            try insertRecording(record)
            orphanIds.append(record.id)
        }
        return orphanIds
    }

    func fetchAllAudioPaths() throws -> Set<String> {
        let sql = "SELECT audio_relative_path FROM recordings WHERE audio_relative_path IS NOT NULL;"
        return try withStatement(sql) { stmt in
            var paths = Set<String>()
            while sqlite3_step(stmt) == SQLITE_ROW {
                if let path = SQLiteBinder.optionalStringColumn(stmt, index: 0) {
                    paths.insert(path)
                }
            }
            return paths
        }
    }

    func fetchAllRecordingIDs() throws -> Set<String> {
        let sql = "SELECT id FROM recordings;"
        return try withStatement(sql) { stmt in
            var ids = Set<String>()
            while sqlite3_step(stmt) == SQLITE_ROW {
                let id = SQLiteBinder.stringColumn(stmt, index: 0).lowercased()
                if !id.isEmpty {
                    ids.insert(id)
                }
            }
            return ids
        }
    }

    func withStatement<T>(_ sql: String, _ body: (OpaquePointer?) throws -> T) throws -> T {
        let db = connection.pointer
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
            throw VaultError.statementFailed(String(cString: sqlite3_errmsg(db)))
        }
        defer { sqlite3_finalize(stmt) }
        return try body(stmt)
    }

    func stepDone(_ stmt: OpaquePointer?) throws {
        let db = connection.pointer
        let code = sqlite3_step(stmt)
        guard code == SQLITE_DONE else {
            throw VaultError.statementFailed(String(cString: sqlite3_errmsg(db)))
        }
    }

    func querySingleString(_ sql: String) throws -> String {
        try withStatement(sql) { stmt in
            guard sqlite3_step(stmt) == SQLITE_ROW else {
                throw VaultError.statementFailed("Expected single row for \(sql)")
            }
            return SQLiteBinder.stringColumn(stmt, index: 0)
        }
    }

    func querySingleInt(_ sql: String) throws -> Int {
        try withStatement(sql) { stmt in
            guard sqlite3_step(stmt) == SQLITE_ROW else {
                throw VaultError.statementFailed("Expected single row for \(sql)")
            }
            return Int(sqlite3_column_int64(stmt, 0))
        }
    }

    func fileSizeBytesIfExists(at url: URL) -> Int64? {
        let fileManager = FileManager.default
        guard fileManager.fileExists(atPath: url.path),
              let attributes = try? fileManager.attributesOfItem(atPath: url.path),
              let number = attributes[.size] as? NSNumber else {
            return nil
        }
        return number.int64Value
    }

    func removeFileIfPresent(at url: URL) throws {
        let fileManager = FileManager.default
        guard fileManager.fileExists(atPath: url.path) else {
            return
        }
        do {
            try fileManager.removeItem(at: url)
        } catch {
            throw VaultError.fileSystemError(error.localizedDescription)
        }
    }
}
