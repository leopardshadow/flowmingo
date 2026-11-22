import CSQLite
import Foundation

extension SQLiteRecordingVault {
    private static let dictionaryColumns = """
        id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status
        """

    public func upsertDictionaryEntry(_ entry: DictionaryEntry) throws {
        let sql = """
            INSERT INTO dictionary_entries (
                \(Self.dictionaryColumns)
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
            ON CONFLICT(id) DO UPDATE SET
                term = excluded.term,
                hints = excluded.hints,
                note = excluded.note,
                enabled = excluded.enabled,
                created_at = excluded.created_at,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at,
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
            SQLiteBinder.bindOptionalDate(stmt, index: 8, value: entry.deletedAt)
            SQLiteBinder.bindText(stmt, index: 9, value: entry.syncStatus.rawValue)
            try stepDone(stmt)
        }
    }

    public func fetchDictionaryEntry(id: UUID) throws -> DictionaryEntry? {
        let sql = """
            SELECT \(Self.dictionaryColumns)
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
        var sql = "SELECT \(Self.dictionaryColumns) FROM dictionary_entries WHERE deleted_at IS NULL"
        if enabledOnly {
            sql += " AND enabled = 1"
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

    public func fetchAllDictionaryEntriesIncludingDeleted() throws -> [DictionaryEntry] {
        let sql = "SELECT \(Self.dictionaryColumns) FROM dictionary_entries ORDER BY created_at ASC;"
        return try withStatement(sql) { stmt in
            var entries: [DictionaryEntry] = []
            while sqlite3_step(stmt) == SQLITE_ROW {
                entries.append(SQLiteRowMapper.decodeDictionaryEntry(from: stmt))
            }
            return entries
        }
    }

    public func hasPendingDictionarySync() throws -> Bool {
        let sql = "SELECT COUNT(1) FROM dictionary_entries WHERE sync_status != ?1;"
        return try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: SyncStatus.synced.rawValue)
            guard sqlite3_step(stmt) == SQLITE_ROW else {
                return false
            }
            return sqlite3_column_int64(stmt, 0) > 0
        }
    }

    public func deleteDictionaryEntry(id: UUID) throws {
        try deleteDictionaryEntry(id: id, now: Date())
    }

    public func deleteDictionaryEntry(id: UUID, now: Date) throws {
        let timestamp = now.timeIntervalSince1970
        let sql = """
            UPDATE dictionary_entries
            SET deleted_at = ?2,
                updated_at = ?2,
                enabled = 0,
                sync_status = ?3
            WHERE id = ?1;
            """
        try withStatement(sql) { stmt in
            SQLiteBinder.bindText(stmt, index: 1, value: id.uuidString)
            sqlite3_bind_double(stmt, 2, timestamp)
            SQLiteBinder.bindText(stmt, index: 3, value: SyncStatus.pendingUpload.rawValue)
            try stepDone(stmt)
        }
    }
}
