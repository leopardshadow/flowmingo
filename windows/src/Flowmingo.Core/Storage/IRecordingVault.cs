using Flowmingo.Core.Models;

namespace Flowmingo.Core.Storage;

public sealed record VaultPragmaInfo(string JournalMode, int Synchronous);

public sealed record CrashRecoveryReport(
    IReadOnlyList<Guid> RescuedRecordingIds,
    IReadOnlyList<Guid> CorruptedRecordingIds,
    IReadOnlyList<Guid> OrphanRecordingIds);

public enum VaultErrorKind
{
    DatabaseOpenFailed,
    StatementFailed,
    RecordNotFound,
    InvalidAudioReplacement,
    FileSystemError,
}

public sealed class VaultException : Exception
{
    public VaultException()
        : this(VaultErrorKind.StatementFailed, "Vault operation failed.")
    {
    }

    public VaultException(string message)
        : this(VaultErrorKind.StatementFailed, message)
    {
    }

    public VaultException(string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = VaultErrorKind.StatementFailed;
    }

    public VaultException(VaultErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public VaultErrorKind Kind { get; }
}

public interface IRecordingVault
{
    string GetAudioFilePath(string relativePath);

    Task<VaultPragmaInfo> GetPragmaInfoAsync(CancellationToken cancellationToken = default);

    Task InsertRecordingAsync(RecordingRecord record, CancellationToken cancellationToken = default);

    Task UpdateRecordingAsync(RecordingRecord record, CancellationToken cancellationToken = default);

    Task<RecordingRecord?> GetRecordingAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecordingRecord>> GetRecordingsAsync(
        RecordingStatus? status = null,
        string? searchQuery = null,
        int? limit = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecordingRecord>> GetRetryableRecordingsAsync(
        CancellationToken cancellationToken = default);

    Task DeleteRecordAsync(Guid id, CancellationToken cancellationToken = default);

    Task DeleteAudioOnlyAsync(Guid id, CancellationToken cancellationToken = default);

    Task DeleteRecordingAsync(
        Guid id,
        AudioDeletionMode mode,
        CancellationToken cancellationToken = default);

    Task<int> DeleteRecordsAsync(
        IEnumerable<Guid> ids,
        AudioDeletionMode mode = AudioDeletionMode.DeleteRecordAndAudio,
        CancellationToken cancellationToken = default);

    Task<RecordingRecord> SwapAudioFileAsync(
        Guid recordingId,
        string newRelativePath,
        AudioFormat newFormat,
        CancellationToken cancellationToken = default);

    Task<CrashRecoveryReport> RecoverOnStartupAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default);

    Task UpsertDictionaryEntryAsync(DictionaryEntry entry, CancellationToken cancellationToken = default);

    Task<DictionaryEntry?> GetDictionaryEntryAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DictionaryEntry>> GetDictionaryEntriesAsync(
        bool enabledOnly = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DictionaryEntry>> GetAllDictionaryEntriesIncludingDeletedAsync(
        CancellationToken cancellationToken = default);

    Task<bool> HasPendingDictionarySyncAsync(CancellationToken cancellationToken = default);

    Task DeleteDictionaryEntryAsync(Guid id, CancellationToken cancellationToken = default);

    Task DeleteDictionaryEntryAsync(
        Guid id,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default);

    Task<string> ExportDictionaryJsonAsync(CancellationToken cancellationToken = default);

    Task<int> ImportDictionaryJsonAsync(string json, CancellationToken cancellationToken = default);
}
