using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Models;
using Microsoft.Data.Sqlite;

namespace Flowmingo.Core.Storage;

/// <summary>
/// Durable SQLite (WAL + synchronous=FULL) recording and personal dictionary vault with crash recovery.
/// </summary>
public sealed class SqliteRecordingVault : IRecordingVault, IDisposable
{
    private const string RecordingColumns =
        "id, created_at, updated_at, status, audio_relative_path, audio_format, "
        + "audio_size_bytes, duration_seconds, raw_transcript, polished_text, "
        + "detected_languages, error_kind, error_message, retry_count, next_retry_at, "
        + "mic_device_name, target_app_bundle_id, provider_id, latency_ms, sync_status";

    private const string SchemaSetupSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = FULL;
        PRAGMA foreign_keys = ON;
        PRAGMA busy_timeout = 5000;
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
        CREATE INDEX IF NOT EXISTS idx_recordings_created_at ON recordings(created_at DESC);
        CREATE INDEX IF NOT EXISTS idx_recordings_status ON recordings(status);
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
        """;

    private const string QueryRecordingsSql =
        "SELECT " + RecordingColumns + " FROM recordings "
        + "WHERE (@status IS NULL OR status = @status) "
        + "AND (@pattern IS NULL OR LOWER(COALESCE(polished_text, '')) LIKE LOWER(@pattern) "
        + "OR LOWER(COALESCE(raw_transcript, '')) LIKE LOWER(@pattern)) "
        + "ORDER BY created_at DESC LIMIT @limit;";

    private const string DictionaryColumns =
        "id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status";

    private const string QueryDictionarySql =
        "SELECT " + DictionaryColumns + " "
        + "FROM dictionary_entries "
        + "WHERE deleted_at IS NULL AND (@enabledOnly = 0 OR enabled = 1) "
        + "ORDER BY created_at ASC;";

    private const string QueryAllDictionaryIncludingDeletedSql =
        "SELECT " + DictionaryColumns + " "
        + "FROM dictionary_entries "
        + "ORDER BY created_at ASC;";

    private static readonly JsonSerializerOptions DictionaryJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new SyncStatusJsonConverter() },
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SqliteConnection _connection;

    public SqliteRecordingVault(string databasePath, string recordingsDirectoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingsDirectoryPath);

        DatabasePath = databasePath;
        RecordingsDirectoryPath = recordingsDirectoryPath;

        try
        {
            string? dbParent = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(dbParent))
            {
                Directory.CreateDirectory(dbParent);
            }

            Directory.CreateDirectory(recordingsDirectoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VaultException(VaultErrorKind.FileSystemError, $"Failed to create vault directories: {ex.Message}", ex);
        }

        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            ConfigureDatabase(_connection);
        }
        catch (SqliteException ex)
        {
            _connection.Dispose();
            throw new VaultException(VaultErrorKind.DatabaseOpenFailed, $"Failed to initialize SQLite database: {ex.Message}", ex);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public string DatabasePath { get; }
    public string RecordingsDirectoryPath { get; }

    public string GetAudioFilePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return Path.Combine(RecordingsDirectoryPath, relativePath);
    }

    public async Task<VaultPragmaInfo> GetPragmaInfoAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string journalMode;
            using (SqliteCommand cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode;";
                object? value = await cmd.ExecuteScalarAsync(cancellationToken);
                journalMode = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }

            int synchronous;
            using (SqliteCommand cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA synchronous;";
                object? value = await cmd.ExecuteScalarAsync(cancellationToken);
                synchronous = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }

            return new VaultPragmaInfo(journalMode, synchronous);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task InsertRecordingAsync(RecordingRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await InsertRecordingLockedAsync(record, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateRecordingAsync(RecordingRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await UpdateRecordingLockedAsync(record, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RecordingRecord?> GetRecordingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await GetRecordingLockedAsync(id, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<RecordingRecord>> GetRecordingsAsync(
        RecordingStatus? status = null,
        string? searchQuery = null,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            string trimmedQuery = searchQuery?.Trim() ?? string.Empty;
            object statusParam = status.HasValue ? status.Value.ToWireValue() : DBNull.Value;
            object patternParam = trimmedQuery.Length > 0 ? $"%{trimmedQuery}%" : DBNull.Value;
            int limitParam = limit.HasValue ? Math.Max(0, limit.Value) : -1;

            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = QueryRecordingsSql;
            cmd.Parameters.AddWithValue("@status", statusParam);
            cmd.Parameters.AddWithValue("@pattern", patternParam);
            cmd.Parameters.AddWithValue("@limit", limitParam);

            List<RecordingRecord> records = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                records.Add(DecodeRecording(reader));
            }

            return records;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite query failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<RecordingRecord>> GetRetryableRecordingsAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT {RecordingColumns} FROM recordings WHERE status = @status ORDER BY created_at ASC;";
            cmd.Parameters.AddWithValue("@status", RecordingStatus.RetryingScheduled.ToWireValue());

            List<RecordingRecord> records = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                records.Add(DecodeRecording(reader));
            }

            return records;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite query failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task DeleteRecordAsync(Guid id, CancellationToken cancellationToken = default) =>
        DeleteRecordingAsync(id, AudioDeletionMode.DeleteRecordAndAudio, cancellationToken);

    public Task DeleteAudioOnlyAsync(Guid id, CancellationToken cancellationToken = default) =>
        DeleteRecordingAsync(id, AudioDeletionMode.DeleteAudioOnly, cancellationToken);

    public async Task DeleteRecordingAsync(
        Guid id,
        AudioDeletionMode mode,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await DeleteRecordingLockedAsync(id, mode, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> DeleteRecordsAsync(
        IEnumerable<Guid> ids,
        AudioDeletionMode mode = AudioDeletionMode.DeleteRecordAndAudio,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            int count = 0;
            foreach (Guid id in ids)
            {
                if (await GetRecordingLockedAsync(id, cancellationToken) is not null)
                {
                    await DeleteRecordingLockedAsync(id, mode, cancellationToken);
                    count++;
                }
            }

            return count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RecordingRecord> SwapAudioFileAsync(
        Guid recordingId,
        string newRelativePath,
        AudioFormat newFormat,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newRelativePath);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            RecordingRecord record = await GetRecordingLockedAsync(recordingId, cancellationToken)
                ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {recordingId} not found.");

            string newFullPath = GetAudioFilePath(newRelativePath);
            long? newSize = GetFileSizeIfPresent(newFullPath);
            if (!newSize.HasValue || newSize.Value <= 0)
            {
                throw new VaultException(
                    VaultErrorKind.InvalidAudioReplacement,
                    $"Replacement audio file is missing or empty at {newRelativePath}");
            }

            string? oldRelativePath = record.AudioRelativePath;
            RecordingRecord updated = record with
            {
                AudioRelativePath = newRelativePath,
                AudioFormat = newFormat,
                AudioSizeBytes = newSize.Value,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            // Zero Audio Loss Invariant 4: Update DB FIRST, then remove old file LAST.
            await UpdateRecordingLockedAsync(updated, cancellationToken);

            if (!string.IsNullOrEmpty(oldRelativePath)
                && !oldRelativePath.Equals(newRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                RemoveFileIfPresent(GetAudioFilePath(oldRelativePath));
            }

            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CrashRecoveryReport> RecoverOnStartupAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset recoveryTime = now ?? DateTimeOffset.UtcNow;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<Guid> rescuedIds = [];
            List<Guid> corruptedIds = [];

            IReadOnlyList<RecordingRecord> stuckRecords = await GetStuckRecordsLockedAsync(cancellationToken);
            foreach (RecordingRecord record in stuckRecords)
            {
                if (string.IsNullOrWhiteSpace(record.AudioRelativePath))
                {
                    await UpdateRecordingLockedAsync(MarkCorrupted(record, recoveryTime), cancellationToken);
                    corruptedIds.Add(record.Id);
                    continue;
                }

                string fullPath = GetAudioFilePath(record.AudioRelativePath);
                bool isWav = record.AudioFormat == AudioFormat.Wav
                    || record.AudioRelativePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

                if (isWav)
                {
                    WavFileInfo? wavInfo = WavHeaderHelper.RepairHeaderIfNeeded(fullPath);
                    if (wavInfo is not null && wavInfo.DataSizeBytes > 0)
                    {
                        double repairedDuration = record.DurationSeconds > 0.0
                            ? record.DurationSeconds
                            : wavInfo.DurationSeconds;
                        long diskLength = new FileInfo(fullPath).Length;
                        RecordingRecord rescued = record with
                        {
                            Status = RecordingStatus.RetryingScheduled,
                            AudioSizeBytes = diskLength,
                            DurationSeconds = repairedDuration,
                            ErrorKind = null,
                            ErrorMessage = "Recovered after unexpected termination",
                            NextRetryAt = recoveryTime,
                            UpdatedAt = recoveryTime,
                        };
                        await UpdateRecordingLockedAsync(rescued, cancellationToken);
                        rescuedIds.Add(record.Id);
                    }
                    else
                    {
                        await UpdateRecordingLockedAsync(MarkCorrupted(record, recoveryTime), cancellationToken);
                        corruptedIds.Add(record.Id);
                    }
                }
                else
                {
                    long? validSize = GetFileSizeIfPresent(fullPath);
                    if (validSize.HasValue && validSize.Value > 0)
                    {
                        RecordingRecord rescued = record with
                        {
                            Status = RecordingStatus.RetryingScheduled,
                            AudioSizeBytes = validSize.Value,
                            ErrorKind = null,
                            ErrorMessage = "Recovered after unexpected termination",
                            NextRetryAt = recoveryTime,
                            UpdatedAt = recoveryTime,
                        };
                        await UpdateRecordingLockedAsync(rescued, cancellationToken);
                        rescuedIds.Add(record.Id);
                    }
                    else
                    {
                        await UpdateRecordingLockedAsync(MarkCorrupted(record, recoveryTime), cancellationToken);
                        corruptedIds.Add(record.Id);
                    }
                }
            }

            List<Guid> orphanIds = await DiscoverOrphanAudioFilesLockedAsync(recoveryTime, cancellationToken);
            return new CrashRecoveryReport(rescuedIds, corruptedIds, orphanIds);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertDictionaryEntryAsync(DictionaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await UpsertDictionaryEntryLockedAsync(entry, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DictionaryEntry?> GetDictionaryEntryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT {DictionaryColumns}
                FROM dictionary_entries WHERE id = @id LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));

            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? DecodeDictionaryEntry(reader) : null;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite query failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<DictionaryEntry>> GetDictionaryEntriesAsync(
        bool enabledOnly = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await GetDictionaryEntriesLockedAsync(enabledOnly, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<DictionaryEntry>> GetAllDictionaryEntriesIncludingDeletedAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = QueryAllDictionaryIncludingDeletedSql;

            List<DictionaryEntry> entries = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                entries.Add(DecodeDictionaryEntry(reader));
            }

            return entries;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite dictionary query failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> HasPendingDictionarySyncAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM dictionary_entries WHERE sync_status != @synced LIMIT 1);";
            cmd.Parameters.AddWithValue("@synced", SyncStatus.Synced.ToWireValue());

            object? scalar = await cmd.ExecuteScalarAsync(cancellationToken);
            return Convert.ToInt32(scalar, CultureInfo.InvariantCulture) != 0;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite pending sync query failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task DeleteDictionaryEntryAsync(Guid id, CancellationToken cancellationToken = default) =>
        DeleteDictionaryEntryAsync(id, DateTimeOffset.UtcNow, cancellationToken);

    public async Task DeleteDictionaryEntryAsync(
        Guid id,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            long deletedAtMs = deletedAt.ToUnixTimeMilliseconds();
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE dictionary_entries
                SET deleted_at = @deleted_at,
                    updated_at = @updated_at,
                    enabled = 0,
                    sync_status = @sync_status
                WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));
            cmd.Parameters.AddWithValue("@deleted_at", deletedAtMs);
            cmd.Parameters.AddWithValue("@updated_at", deletedAtMs);
            cmd.Parameters.AddWithValue("@sync_status", SyncStatus.PendingUpload.ToWireValue());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite soft-delete failed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ExportDictionaryJsonAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DictionaryEntry> entries = await GetDictionaryEntriesAsync(enabledOnly: false, cancellationToken);
        return JsonSerializer.Serialize(entries, DictionaryJsonOptions);
    }

    public async Task<int> ImportDictionaryJsonAsync(string json, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        List<DictionaryEntry>? imported;
        try
        {
            imported = JsonSerializer.Deserialize<List<DictionaryEntry>>(json, DictionaryJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"Invalid dictionary JSON: {ex.Message}", ex);
        }

        if (imported is null || imported.Count == 0)
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<DictionaryEntry> existing = await GetDictionaryEntriesLockedAsync(enabledOnly: false, cancellationToken);
            Dictionary<Guid, DictionaryEntry> byId = existing.ToDictionary(e => e.Id);
            Dictionary<string, DictionaryEntry> byTerm = new(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in existing)
            {
                byTerm[entry.Term.Trim()] = entry;
            }

            DateTimeOffset importNow = DateTimeOffset.UtcNow;
            int processed = 0;
            foreach (DictionaryEntry candidate in imported)
            {
                if (candidate.DeletedAt.HasValue)
                {
                    continue;
                }

                string trimmedTerm = candidate.Term.Trim();
                if (trimmedTerm.Length == 0)
                {
                    continue;
                }

                DictionaryEntry toPersist;
                if (byId.TryGetValue(candidate.Id, out DictionaryEntry? existingById))
                {
                    toPersist = candidate with
                    {
                        Id = existingById.Id,
                        Term = trimmedTerm,
                        CreatedAt = existingById.CreatedAt,
                        UpdatedAt = importNow,
                        DeletedAt = null,
                        SyncStatus = SyncStatus.PendingUpload,
                    };
                }
                else if (byTerm.TryGetValue(trimmedTerm, out DictionaryEntry? existingByTerm))
                {
                    toPersist = candidate with
                    {
                        Id = existingByTerm.Id,
                        Term = trimmedTerm,
                        CreatedAt = existingByTerm.CreatedAt,
                        UpdatedAt = importNow,
                        DeletedAt = null,
                        SyncStatus = SyncStatus.PendingUpload,
                    };
                }
                else
                {
                    toPersist = candidate with
                    {
                        Id = candidate.Id == Guid.Empty ? Guid.NewGuid() : candidate.Id,
                        Term = trimmedTerm,
                        UpdatedAt = importNow,
                        DeletedAt = null,
                        SyncStatus = SyncStatus.PendingUpload,
                    };
                }

                await UpsertDictionaryEntryLockedAsync(toPersist, cancellationToken);
                byId[toPersist.Id] = toPersist;
                byTerm[trimmedTerm] = toPersist;
                processed++;
            }

            return processed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _connection.Dispose();
        _gate.Dispose();
    }

    private static void ConfigureDatabase(SqliteConnection connection)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = SchemaSetupSql;
        cmd.ExecuteNonQuery();

        EnsureDictionaryDeletedAtColumn(connection);
    }

    private static void EnsureDictionaryDeletedAtColumn(SqliteConnection connection)
    {
        bool hasDeletedAt = false;
        using (SqliteCommand infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(dictionary_entries);";
            using SqliteDataReader reader = infoCmd.ExecuteReader();
            while (reader.Read())
            {
                string colName = reader.GetString(1);
                if (colName.Equals("deleted_at", StringComparison.OrdinalIgnoreCase))
                {
                    hasDeletedAt = true;
                    break;
                }
            }
        }

        if (!hasDeletedAt)
        {
            using SqliteCommand alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE dictionary_entries ADD COLUMN deleted_at INTEGER;";
            alterCmd.ExecuteNonQuery();
        }
    }

    private async Task InsertRecordingLockedAsync(RecordingRecord record, CancellationToken cancellationToken)
    {
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO recordings ({RecordingColumns})
                VALUES (
                    @id, @created_at, @updated_at, @status, @audio_relative_path, @audio_format,
                    @audio_size_bytes, @duration_seconds, @raw_transcript, @polished_text,
                    @detected_languages, @error_kind, @error_message, @retry_count, @next_retry_at,
                    @mic_device_name, @target_app_bundle_id, @provider_id, @latency_ms, @sync_status
                );
                """;
            BindRecordingParameters(cmd, record);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite insert failed: {ex.Message}", ex);
        }
    }

    private async Task UpdateRecordingLockedAsync(RecordingRecord record, CancellationToken cancellationToken)
    {
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE recordings SET
                    created_at = @created_at,
                    updated_at = @updated_at,
                    status = @status,
                    audio_relative_path = @audio_relative_path,
                    audio_format = @audio_format,
                    audio_size_bytes = @audio_size_bytes,
                    duration_seconds = @duration_seconds,
                    raw_transcript = @raw_transcript,
                    polished_text = @polished_text,
                    detected_languages = @detected_languages,
                    error_kind = @error_kind,
                    error_message = @error_message,
                    retry_count = @retry_count,
                    next_retry_at = @next_retry_at,
                    mic_device_name = @mic_device_name,
                    target_app_bundle_id = @target_app_bundle_id,
                    provider_id = @provider_id,
                    latency_ms = @latency_ms,
                    sync_status = @sync_status
                WHERE id = @id;
                """;
            BindRecordingParameters(cmd, record);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite update failed: {ex.Message}", ex);
        }
    }

    private async Task<RecordingRecord?> GetRecordingLockedAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT {RecordingColumns} FROM recordings WHERE id = @id LIMIT 1;";
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));

            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? DecodeRecording(reader) : null;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite query failed: {ex.Message}", ex);
        }
    }

    private async Task DeleteRecordingLockedAsync(
        Guid id,
        AudioDeletionMode mode,
        CancellationToken cancellationToken)
    {
        RecordingRecord record = await GetRecordingLockedAsync(id, cancellationToken)
            ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {id} not found.");

        string? relativePath = record.AudioRelativePath;

        // DB-First deletion so a DB failure never leaves a surviving DB row pointing to a missing file.
        if (mode == AudioDeletionMode.DeleteRecordAndAudio)
        {
            try
            {
                using SqliteCommand cmd = _connection.CreateCommand();
                cmd.CommandText = "DELETE FROM recordings WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", id.ToString("D"));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqliteException ex)
            {
                throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite delete failed: {ex.Message}", ex);
            }
        }
        else
        {
            RecordingRecord updated = record with
            {
                AudioRelativePath = null,
                AudioFormat = null,
                AudioSizeBytes = 0,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await UpdateRecordingLockedAsync(updated, cancellationToken);
        }

        if (!string.IsNullOrEmpty(relativePath))
        {
            RemoveFileIfPresent(GetAudioFilePath(relativePath));
        }
    }

    private async Task<IReadOnlyList<RecordingRecord>> GetStuckRecordsLockedAsync(CancellationToken cancellationToken)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {RecordingColumns} FROM recordings
            WHERE status IN (@s1, @s2, @s3)
            ORDER BY created_at ASC;
            """;
        cmd.Parameters.AddWithValue("@s1", RecordingStatus.Recording.ToWireValue());
        cmd.Parameters.AddWithValue("@s2", RecordingStatus.RecordedPending.ToWireValue());
        cmd.Parameters.AddWithValue("@s3", RecordingStatus.Transcribing.ToWireValue());

        List<RecordingRecord> records = [];
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(DecodeRecording(reader));
        }

        return records;
    }

    private async Task<List<Guid>> DiscoverOrphanAudioFilesLockedAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        HashSet<string> registeredPaths = await GetAllAudioPathsLockedAsync(cancellationToken);
        HashSet<string> registeredIds = await GetAllRecordingIdsLockedAsync(cancellationToken);

        string[] files;
        try
        {
            files = Directory.GetFiles(RecordingsDirectoryPath);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VaultException(VaultErrorKind.FileSystemError, $"Failed to scan recordings directory: {ex.Message}", ex);
        }

        List<Guid> orphanIds = [];
        foreach (string fullPath in files)
        {
            string relativePath = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(relativePath) || relativePath.StartsWith('.'))
            {
                continue;
            }

            if (relativePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || relativePath.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AudioFormat? format = FlowmingoEnumExtensions.ParseAudioFormat(Path.GetExtension(relativePath));
            if (!format.HasValue)
            {
                continue;
            }

            if (registeredPaths.Contains(relativePath))
            {
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(relativePath);
            if (registeredIds.Contains(stem))
            {
                continue;
            }

            double repairedDuration;
            if (format.Value == AudioFormat.Wav)
            {
                WavFileInfo? wavInfo = WavHeaderHelper.RepairHeaderIfNeeded(fullPath);
                if (wavInfo is null || wavInfo.DataSizeBytes <= 0)
                {
                    continue;
                }

                repairedDuration = wavInfo.DurationSeconds;
            }
            else
            {
                long? size = GetFileSizeIfPresent(fullPath);
                if (!size.HasValue || size.Value <= 0)
                {
                    continue;
                }

                repairedDuration = 0.0;
            }

            long diskLength = new FileInfo(fullPath).Length;
            var record = new RecordingRecord
            {
                Id = Guid.NewGuid(),
                CreatedAt = now,
                UpdatedAt = now,
                Status = RecordingStatus.RetryingScheduled,
                AudioRelativePath = relativePath,
                AudioFormat = format.Value,
                AudioSizeBytes = diskLength,
                DurationSeconds = repairedDuration,
                ErrorMessage = "Recovered orphan audio file from disk",
                NextRetryAt = now,
            };

            await InsertRecordingLockedAsync(record, cancellationToken);
            orphanIds.Add(record.Id);
        }

        return orphanIds;
    }

    private async Task<HashSet<string>> GetAllAudioPathsLockedAsync(CancellationToken cancellationToken)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT audio_relative_path FROM recordings WHERE audio_relative_path IS NOT NULL;";

        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!await reader.IsDBNullAsync(0, cancellationToken))
            {
                paths.Add(reader.GetString(0));
            }
        }

        return paths;
    }

    private async Task<HashSet<string>> GetAllRecordingIdsLockedAsync(CancellationToken cancellationToken)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM recordings;";

        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!await reader.IsDBNullAsync(0, cancellationToken))
            {
                ids.Add(reader.GetString(0));
            }
        }

        return ids;
    }

    private async Task UpsertDictionaryEntryLockedAsync(DictionaryEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO dictionary_entries (
                    id, term, hints, note, enabled, created_at, updated_at, deleted_at, sync_status
                ) VALUES (
                    @id, @term, @hints, @note, @enabled, @created_at, @updated_at, @deleted_at, @sync_status
                )
                ON CONFLICT(id) DO UPDATE SET
                    term = excluded.term,
                    hints = excluded.hints,
                    note = excluded.note,
                    enabled = excluded.enabled,
                    updated_at = excluded.updated_at,
                    deleted_at = excluded.deleted_at,
                    sync_status = excluded.sync_status;
                """;
            cmd.Parameters.AddWithValue("@id", entry.Id.ToString("D"));
            cmd.Parameters.AddWithValue("@term", entry.Term);
            cmd.Parameters.AddWithValue("@hints", JsonSerializer.Serialize(entry.Hints));
            cmd.Parameters.AddWithValue("@note", (object?)entry.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@enabled", entry.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@updated_at", entry.UpdatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@deleted_at", entry.DeletedAt.HasValue ? entry.DeletedAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("@sync_status", entry.SyncStatus.ToWireValue());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite dictionary upsert failed: {ex.Message}", ex);
        }
    }

    private async Task<IReadOnlyList<DictionaryEntry>> GetDictionaryEntriesLockedAsync(
        bool enabledOnly,
        CancellationToken cancellationToken)
    {
        try
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = QueryDictionarySql;
            cmd.Parameters.AddWithValue("@enabledOnly", enabledOnly ? 1 : 0);

            List<DictionaryEntry> entries = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                entries.Add(DecodeDictionaryEntry(reader));
            }

            return entries;
        }
        catch (SqliteException ex)
        {
            throw new VaultException(VaultErrorKind.StatementFailed, $"SQLite dictionary query failed: {ex.Message}", ex);
        }
    }

    private static RecordingRecord MarkCorrupted(RecordingRecord record, DateTimeOffset now) =>
        record with
        {
            Status = RecordingStatus.FailedActionRequired,
            AudioSizeBytes = 0,
            ErrorKind = TranscriptionErrorKind.AudioCorrupted,
            ErrorMessage = "Audio file missing, empty, or corrupted after crash",
            NextRetryAt = null,
            UpdatedAt = now,
        };

    private static void BindRecordingParameters(SqliteCommand cmd, RecordingRecord record)
    {
        cmd.Parameters.AddWithValue("@id", record.Id.ToString("D"));
        cmd.Parameters.AddWithValue("@created_at", record.CreatedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@updated_at", record.UpdatedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@status", record.Status.ToWireValue());
        cmd.Parameters.AddWithValue("@audio_relative_path", (object?)record.AudioRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@audio_format", (object?)record.AudioFormat?.ToWireValue() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@audio_size_bytes", record.AudioSizeBytes);
        cmd.Parameters.AddWithValue("@duration_seconds", record.DurationSeconds);
        cmd.Parameters.AddWithValue("@raw_transcript", (object?)record.RawTranscript ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@polished_text", (object?)record.PolishedText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@detected_languages", JsonSerializer.Serialize(record.DetectedLanguages));
        cmd.Parameters.AddWithValue("@error_kind", (object?)record.ErrorKind?.ToWireValue() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@error_message", (object?)record.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@retry_count", record.RetryCount);
        cmd.Parameters.AddWithValue("@next_retry_at", record.NextRetryAt.HasValue ? record.NextRetryAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
        cmd.Parameters.AddWithValue("@mic_device_name", (object?)record.MicDeviceName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@target_app_bundle_id", (object?)record.TargetAppBundleId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@provider_id", (object?)record.ProviderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@latency_ms", record.LatencyMs.HasValue ? record.LatencyMs.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@sync_status", record.SyncStatus.ToWireValue());
    }

    private static RecordingRecord DecodeRecording(SqliteDataReader reader) =>
        new()
        {
            Id = Guid.Parse(reader.GetString(0)),
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
            Status = FlowmingoEnumExtensions.ParseRecordingStatus(reader.GetString(3)) ?? RecordingStatus.FailedActionRequired,
            AudioRelativePath = reader.IsDBNull(4) ? null : reader.GetString(4),
            AudioFormat = reader.IsDBNull(5) ? null : FlowmingoEnumExtensions.ParseAudioFormat(reader.GetString(5)),
            AudioSizeBytes = reader.GetInt64(6),
            DurationSeconds = reader.GetDouble(7),
            RawTranscript = reader.IsDBNull(8) ? null : reader.GetString(8),
            PolishedText = reader.IsDBNull(9) ? null : reader.GetString(9),
            DetectedLanguages = DecodeStringList(reader.IsDBNull(10) ? null : reader.GetString(10)),
            ErrorKind = reader.IsDBNull(11) ? null : FlowmingoEnumExtensions.ParseTranscriptionErrorKind(reader.GetString(11)),
            ErrorMessage = reader.IsDBNull(12) ? null : reader.GetString(12),
            RetryCount = reader.GetInt32(13),
            NextRetryAt = reader.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(14)),
            MicDeviceName = reader.IsDBNull(15) ? null : reader.GetString(15),
            TargetAppBundleId = reader.IsDBNull(16) ? null : reader.GetString(16),
            ProviderId = reader.IsDBNull(17) ? null : reader.GetString(17),
            LatencyMs = reader.IsDBNull(18) ? null : reader.GetInt32(18),
            SyncStatus = FlowmingoEnumExtensions.ParseSyncStatus(reader.GetString(19)) ?? SyncStatus.LocalOnly,
        };

    private static DictionaryEntry DecodeDictionaryEntry(SqliteDataReader reader) =>
        new()
        {
            Id = Guid.Parse(reader.GetString(0)),
            Term = reader.GetString(1),
            Hints = DecodeStringList(reader.IsDBNull(2) ? null : reader.GetString(2)),
            Note = reader.IsDBNull(3) ? null : reader.GetString(3),
            Enabled = reader.GetInt32(4) != 0,
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            DeletedAt = reader.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
            SyncStatus = FlowmingoEnumExtensions.ParseSyncStatus(reader.GetString(8)) ?? SyncStatus.LocalOnly,
        };

    private static string[] DecodeStringList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(raw) ?? Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static long? GetFileSizeIfPresent(string fullPath)
    {
        var info = new FileInfo(fullPath);
        return info.Exists ? info.Length : null;
    }

    private static void RemoveFileIfPresent(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return;
        }

        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VaultException(VaultErrorKind.FileSystemError, $"Failed to delete file {fullPath}: {ex.Message}", ex);
        }
    }

    private sealed class SyncStatusJsonConverter : JsonConverter<SyncStatus>
    {
        public override SyncStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? value = reader.GetString();
            return FlowmingoEnumExtensions.ParseSyncStatus(value) ?? SyncStatus.LocalOnly;
        }

        public override void Write(Utf8JsonWriter writer, SyncStatus value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToWireValue());
    }
}
