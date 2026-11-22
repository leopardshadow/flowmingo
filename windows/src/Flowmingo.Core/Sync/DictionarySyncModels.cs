using Flowmingo.Core.Models;

namespace Flowmingo.Core.Sync;

public interface IGistTokenProvider
{
    Task<string?> GetGistTokenAsync(CancellationToken cancellationToken = default);
}

public interface IDictionarySyncEngine
{
    Task<DictionarySyncResult> SyncAsync(
        GistSyncConfiguration configuration,
        bool forceFullSync = false,
        CancellationToken cancellationToken = default);
}

public sealed record GistSyncConfiguration(
    string? GistId = null,
    string? LastETag = null,
    string BaseEndpoint = GitHubGistDictionarySyncEngine.DefaultBaseEndpoint,
    string FileName = GitHubGistDictionarySyncEngine.DefaultFileName,
    string GistDescription = GitHubGistDictionarySyncEngine.DefaultGistDescription,
    TimeSpan? Timeout = null);

public sealed record DictionaryMergeResult(
    IReadOnlyList<DictionaryEntry> MergedEntries,
    bool ShouldPushToRemote,
    int LocalChangesApplied,
    int ActiveEntryCount,
    int TombstoneCount);

public sealed record DictionarySyncResult(
    string GistId,
    string? ETag,
    DateTimeOffset SyncedAtUtc,
    bool NotModified,
    bool PushedToRemote,
    bool CreatedNewGist,
    bool DiscoveredExistingGist,
    int ActiveEntryCount,
    int TombstoneCount,
    int LocalChangesApplied);

public enum DictionarySyncErrorKind
{
    MissingToken,
    AuthInvalid,
    GistNotFound,
    RateLimited,
    ServerError,
    NetworkOffline,
    Timeout,
    InvalidResponse,
    Unknown,
}

public static class DictionarySyncErrorExtensions
{
    public static bool IsRetryable(this DictionarySyncErrorKind kind) => kind switch
    {
        DictionarySyncErrorKind.RateLimited
            or DictionarySyncErrorKind.ServerError
            or DictionarySyncErrorKind.NetworkOffline
            or DictionarySyncErrorKind.Timeout
            or DictionarySyncErrorKind.InvalidResponse
            or DictionarySyncErrorKind.Unknown => true,
        DictionarySyncErrorKind.MissingToken
            or DictionarySyncErrorKind.AuthInvalid
            or DictionarySyncErrorKind.GistNotFound => false,
        _ => true,
    };

    public static string GetUserFacingSummary(this DictionarySyncErrorKind kind) => kind switch
    {
        DictionarySyncErrorKind.MissingToken => "尚未設定 GitHub Token，請輸入具備 gist 權限的 Personal Access Token。",
        DictionarySyncErrorKind.AuthInvalid => "GitHub Token 無效或未勾選 gist 權限，本機變更已安全保留。",
        DictionarySyncErrorKind.GistNotFound => "找不到指定的 Gist ID，請檢查設定或清空 Gist ID 讓 App 重新自動尋找或建立。",
        DictionarySyncErrorKind.RateLimited => "GitHub API 請求頻率受限，本機變更已安全保留，將於下次週期自動重試。",
        DictionarySyncErrorKind.ServerError => "GitHub 服務暫時異常，本機變更已安全保留，將於下次週期自動重試。",
        DictionarySyncErrorKind.NetworkOffline => "目前網路離線，本機變更已安全保留，將於恢復連線後自動同步。",
        DictionarySyncErrorKind.Timeout => "GitHub 同步逾時，本機變更已安全保留，將於下次週期自動重試。",
        DictionarySyncErrorKind.InvalidResponse => "GitHub Gist 回傳格式異常，本機變更已安全保留。",
        DictionarySyncErrorKind.Unknown => "字典同步發生未知錯誤，本機變更已安全保留。",
        _ => "字典同步發生未知錯誤，本機變更已安全保留。",
    };
}

public sealed class DictionarySyncException : Exception
{
    public DictionarySyncException()
        : this(DictionarySyncErrorKind.Unknown, "Dictionary sync failed.")
    {
    }

    public DictionarySyncException(string message)
        : this(DictionarySyncErrorKind.Unknown, message)
    {
    }

    public DictionarySyncException(string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = DictionarySyncErrorKind.Unknown;
    }

    public DictionarySyncException(
        DictionarySyncErrorKind kind,
        string message,
        int? httpStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        HttpStatusCode = httpStatusCode;
    }

    public DictionarySyncErrorKind Kind { get; }
    public int? HttpStatusCode { get; }
}
