import CSQLite
import Foundation

final class SQLiteConnectionHandle: @unchecked Sendable {
    let pointer: OpaquePointer

    init(pointer: OpaquePointer) {
        self.pointer = pointer
    }

    deinit {
        sqlite3_close(pointer)
    }
}

enum SQLiteBinder {
    static func bindText(_ stmt: OpaquePointer?, index: Int32, value: String) {
        sqlite3_bind_text(stmt, index, value, -1, flowmingo_sqlite_transient())
    }

    static func bindOptionalText(_ stmt: OpaquePointer?, index: Int32, value: String?) {
        if let value {
            sqlite3_bind_text(stmt, index, value, -1, flowmingo_sqlite_transient())
        } else {
            sqlite3_bind_null(stmt, index)
        }
    }

    static func bindOptionalInt64(_ stmt: OpaquePointer?, index: Int32, value: Int64?) {
        if let value {
            sqlite3_bind_int64(stmt, index, value)
        } else {
            sqlite3_bind_null(stmt, index)
        }
    }

    static func bindOptionalDate(_ stmt: OpaquePointer?, index: Int32, value: Date?) {
        if let value {
            sqlite3_bind_double(stmt, index, value.timeIntervalSince1970)
        } else {
            sqlite3_bind_null(stmt, index)
        }
    }

    static func stringColumn(_ stmt: OpaquePointer?, index: Int32) -> String {
        guard let cString = sqlite3_column_text(stmt, index) else {
            return ""
        }
        return String(cString: cString)
    }

    static func optionalStringColumn(_ stmt: OpaquePointer?, index: Int32) -> String? {
        guard sqlite3_column_type(stmt, index) != SQLITE_NULL,
              let cString = sqlite3_column_text(stmt, index) else {
            return nil
        }
        return String(cString: cString)
    }

    static func optionalIntColumn(_ stmt: OpaquePointer?, index: Int32) -> Int? {
        guard sqlite3_column_type(stmt, index) != SQLITE_NULL else {
            return nil
        }
        return Int(sqlite3_column_int64(stmt, index))
    }

    static func optionalDateColumn(_ stmt: OpaquePointer?, index: Int32) -> Date? {
        guard sqlite3_column_type(stmt, index) != SQLITE_NULL else {
            return nil
        }
        return Date(timeIntervalSince1970: sqlite3_column_double(stmt, index))
    }

    static func encodeStringArray(_ array: [String]) -> String {
        guard let data = try? JSONEncoder().encode(array) else {
            return "[]"
        }
        return String(bytes: data, encoding: .utf8) ?? "[]"
    }

    static func decodeStringArray(_ raw: String) -> [String] {
        let data = Data(raw.utf8)
        guard let decoded = try? JSONDecoder().decode([String].self, from: data) else {
            return []
        }
        return decoded
    }
}

enum SQLiteRowMapper {
    static func bindRecording(_ record: RecordingRecord, to stmt: OpaquePointer?) {
        SQLiteBinder.bindText(stmt, index: 1, value: record.id.uuidString)
        sqlite3_bind_double(stmt, 2, record.createdAt.timeIntervalSince1970)
        sqlite3_bind_double(stmt, 3, record.updatedAt.timeIntervalSince1970)
        SQLiteBinder.bindText(stmt, index: 4, value: record.status.rawValue)
        SQLiteBinder.bindOptionalText(stmt, index: 5, value: record.audioRelativePath)
        SQLiteBinder.bindOptionalText(stmt, index: 6, value: record.audioFormat?.rawValue)
        sqlite3_bind_int64(stmt, 7, record.audioSizeBytes)
        sqlite3_bind_double(stmt, 8, record.durationSeconds)
        SQLiteBinder.bindOptionalText(stmt, index: 9, value: record.rawTranscript)
        SQLiteBinder.bindOptionalText(stmt, index: 10, value: record.polishedText)
        SQLiteBinder.bindText(stmt, index: 11, value: SQLiteBinder.encodeStringArray(record.detectedLanguages))
        SQLiteBinder.bindOptionalText(stmt, index: 12, value: record.errorKind?.rawValue)
        SQLiteBinder.bindOptionalText(stmt, index: 13, value: record.errorMessage)
        sqlite3_bind_int64(stmt, 14, Int64(record.retryCount))
        SQLiteBinder.bindOptionalDate(stmt, index: 15, value: record.nextRetryAt)
        SQLiteBinder.bindOptionalText(stmt, index: 16, value: record.micDeviceName)
        SQLiteBinder.bindOptionalText(stmt, index: 17, value: record.targetAppBundleId)
        SQLiteBinder.bindOptionalText(stmt, index: 18, value: record.providerId)
        SQLiteBinder.bindOptionalInt64(stmt, index: 19, value: record.latencyMs.map(Int64.init))
        SQLiteBinder.bindText(stmt, index: 20, value: record.syncStatus.rawValue)
    }

    static func decodeRecording(from stmt: OpaquePointer?) -> RecordingRecord {
        let idString = SQLiteBinder.stringColumn(stmt, index: 0)
        let id = UUID(uuidString: idString) ?? UUID()
        let createdAt = Date(timeIntervalSince1970: sqlite3_column_double(stmt, 1))
        let updatedAt = Date(timeIntervalSince1970: sqlite3_column_double(stmt, 2))
        let status = RecordingStatus(rawValue: SQLiteBinder.stringColumn(stmt, index: 3)) ?? .failedActionRequired
        let audioRelativePath = SQLiteBinder.optionalStringColumn(stmt, index: 4)
        let audioFormat = SQLiteBinder.optionalStringColumn(stmt, index: 5).flatMap(AudioFormat.init(rawValue:))
        let audioSizeBytes = sqlite3_column_int64(stmt, 6)
        let durationSeconds = sqlite3_column_double(stmt, 7)
        let rawTranscript = SQLiteBinder.optionalStringColumn(stmt, index: 8)
        let polishedText = SQLiteBinder.optionalStringColumn(stmt, index: 9)
        let languages = SQLiteBinder.decodeStringArray(SQLiteBinder.stringColumn(stmt, index: 10))
        let errorKind = SQLiteBinder.optionalStringColumn(stmt, index: 11)
            .flatMap(TranscriptionErrorKind.init(rawValue:))
        let errorMessage = SQLiteBinder.optionalStringColumn(stmt, index: 12)
        let retryCount = Int(sqlite3_column_int64(stmt, 13))
        let nextRetryAt = SQLiteBinder.optionalDateColumn(stmt, index: 14)
        let micDeviceName = SQLiteBinder.optionalStringColumn(stmt, index: 15)
        let targetAppBundleId = SQLiteBinder.optionalStringColumn(stmt, index: 16)
        let providerId = SQLiteBinder.optionalStringColumn(stmt, index: 17)
        let latencyMs = SQLiteBinder.optionalIntColumn(stmt, index: 18)
        let syncStatus = SyncStatus(rawValue: SQLiteBinder.stringColumn(stmt, index: 19)) ?? .localOnly

        return RecordingRecord(
            id: id,
            createdAt: createdAt,
            updatedAt: updatedAt,
            status: status,
            audioRelativePath: audioRelativePath,
            audioFormat: audioFormat,
            audioSizeBytes: audioSizeBytes,
            durationSeconds: durationSeconds,
            rawTranscript: rawTranscript,
            polishedText: polishedText,
            detectedLanguages: languages,
            errorKind: errorKind,
            errorMessage: errorMessage,
            retryCount: retryCount,
            nextRetryAt: nextRetryAt,
            micDeviceName: micDeviceName,
            targetAppBundleId: targetAppBundleId,
            providerId: providerId,
            latencyMs: latencyMs,
            syncStatus: syncStatus
        )
    }

    static func decodeDictionaryEntry(from stmt: OpaquePointer?) -> DictionaryEntry {
        let id = UUID(uuidString: SQLiteBinder.stringColumn(stmt, index: 0)) ?? UUID()
        let term = SQLiteBinder.stringColumn(stmt, index: 1)
        let hints = SQLiteBinder.decodeStringArray(SQLiteBinder.stringColumn(stmt, index: 2))
        let note = SQLiteBinder.optionalStringColumn(stmt, index: 3)
        let enabled = sqlite3_column_int64(stmt, 4) != 0
        let createdAt = Date(timeIntervalSince1970: sqlite3_column_double(stmt, 5))
        let updatedAt = Date(timeIntervalSince1970: sqlite3_column_double(stmt, 6))
        let deletedAt = SQLiteBinder.optionalDateColumn(stmt, index: 7)
        let syncStatus = SyncStatus(rawValue: SQLiteBinder.stringColumn(stmt, index: 8)) ?? .localOnly

        return DictionaryEntry(
            id: id,
            term: term,
            hints: hints,
            note: note,
            enabled: enabled,
            createdAt: createdAt,
            updatedAt: updatedAt,
            deletedAt: deletedAt,
            syncStatus: syncStatus
        )
    }
}

enum SQLiteSchema {
    static let setupStatements: [String] = [
        "PRAGMA journal_mode = WAL;",
        "PRAGMA synchronous = FULL;",
        "PRAGMA foreign_keys = ON;",
        "PRAGMA busy_timeout = 5000;",
        """
        CREATE TABLE IF NOT EXISTS recordings (
            id TEXT PRIMARY KEY NOT NULL,
            created_at REAL NOT NULL,
            updated_at REAL NOT NULL,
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
            next_retry_at REAL,
            mic_device_name TEXT,
            target_app_bundle_id TEXT,
            provider_id TEXT,
            latency_ms INTEGER,
            sync_status TEXT NOT NULL DEFAULT 'localOnly'
        );
        """,
        "CREATE INDEX IF NOT EXISTS idx_recordings_created_at ON recordings(created_at DESC);",
        "CREATE INDEX IF NOT EXISTS idx_recordings_status ON recordings(status);",
        """
        CREATE TABLE IF NOT EXISTS dictionary_entries (
            id TEXT PRIMARY KEY NOT NULL,
            term TEXT NOT NULL,
            hints TEXT NOT NULL DEFAULT '[]',
            note TEXT,
            enabled INTEGER NOT NULL DEFAULT 1,
            created_at REAL NOT NULL,
            updated_at REAL NOT NULL,
            deleted_at REAL,
            sync_status TEXT NOT NULL DEFAULT 'localOnly'
        );
        """
    ]

    static func migrateDatabase(_ db: OpaquePointer) throws {
        if try !hasColumn(db, table: "dictionary_entries", column: "deleted_at") {
            let alterSQL = "ALTER TABLE dictionary_entries ADD COLUMN deleted_at REAL;"
            var errorPointer: UnsafeMutablePointer<CChar>?
            let result = sqlite3_exec(db, alterSQL, nil, nil, &errorPointer)
            if result != SQLITE_OK {
                let message = errorPointer.map { String(cString: $0) } ?? "SQLite migration failed"
                sqlite3_free(errorPointer)
                throw VaultError.statementFailed(message)
            }
        }
    }

    private static func hasColumn(_ db: OpaquePointer, table: String, column: String) throws -> Bool {
        let sql = "PRAGMA table_info(\(table));"
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK else {
            throw VaultError.statementFailed(String(cString: sqlite3_errmsg(db)))
        }
        defer { sqlite3_finalize(stmt) }

        while sqlite3_step(stmt) == SQLITE_ROW {
            if SQLiteBinder.stringColumn(stmt, index: 1).lowercased() == column.lowercased() {
                return true
            }
        }
        return false
    }
}
