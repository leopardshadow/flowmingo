using System.Text.Json.Serialization;

namespace Flowmingo.Core.Models;

public enum RecordingStatus
{
    Recording,
    CancelledSaved,
    RecordedPending,
    Transcribing,
    RetryingScheduled,
    FailedActionRequired,
    Completed,
}

public enum AudioFormat
{
    Caf,
    M4a,
    Wav,
}

public enum TranscriptionErrorKind
{
    NetworkOffline,
    Timeout,
    RateLimited,
    ServerError,
    AuthInvalid,
    QuotaExceeded,
    AudioCorrupted,
    InvalidResponse,
    Unknown,
}

public enum SyncStatus
{
    LocalOnly,
    PendingUpload,
    Synced,
}

public enum AudioDeletionMode
{
    DeleteRecordAndAudio,
    DeleteAudioOnly,
}

public static class FlowmingoEnumExtensions
{
    public static string ToWireValue(this RecordingStatus status) => status switch
    {
        RecordingStatus.Recording => "recording",
        RecordingStatus.CancelledSaved => "cancelledSaved",
        RecordingStatus.RecordedPending => "recordedPending",
        RecordingStatus.Transcribing => "transcribing",
        RecordingStatus.RetryingScheduled => "retryingScheduled",
        RecordingStatus.FailedActionRequired => "failedActionRequired",
        RecordingStatus.Completed => "completed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported recording status."),
    };

    public static RecordingStatus? ParseRecordingStatus(string? value) => value switch
    {
        "recording" => RecordingStatus.Recording,
        "cancelledSaved" => RecordingStatus.CancelledSaved,
        "recordedPending" => RecordingStatus.RecordedPending,
        "transcribing" => RecordingStatus.Transcribing,
        "retryingScheduled" => RecordingStatus.RetryingScheduled,
        "failedActionRequired" => RecordingStatus.FailedActionRequired,
        "completed" => RecordingStatus.Completed,
        _ => null,
    };

    public static string ToWireValue(this AudioFormat format) => format switch
    {
        AudioFormat.Caf => "caf",
        AudioFormat.M4a => "m4a",
        AudioFormat.Wav => "wav",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported audio format."),
    };

    public static AudioFormat? ParseAudioFormat(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim().TrimStart('.');
        if (trimmed.Equals("caf", StringComparison.OrdinalIgnoreCase))
        {
            return AudioFormat.Caf;
        }

        if (trimmed.Equals("m4a", StringComparison.OrdinalIgnoreCase))
        {
            return AudioFormat.M4a;
        }

        if (trimmed.Equals("wav", StringComparison.OrdinalIgnoreCase))
        {
            return AudioFormat.Wav;
        }

        return null;
    }

    public static string GetMimeType(this AudioFormat format) => format switch
    {
        AudioFormat.Caf => "audio/x-caf",
        AudioFormat.M4a => "audio/mp4",
        AudioFormat.Wav => "audio/wav",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported audio format."),
    };

    public static string GetFileExtension(this AudioFormat format) => format.ToWireValue();

    public static string ToWireValue(this TranscriptionErrorKind kind) => kind switch
    {
        TranscriptionErrorKind.NetworkOffline => "networkOffline",
        TranscriptionErrorKind.Timeout => "timeout",
        TranscriptionErrorKind.RateLimited => "rateLimited",
        TranscriptionErrorKind.ServerError => "serverError",
        TranscriptionErrorKind.AuthInvalid => "authInvalid",
        TranscriptionErrorKind.QuotaExceeded => "quotaExceeded",
        TranscriptionErrorKind.AudioCorrupted => "audioCorrupted",
        TranscriptionErrorKind.InvalidResponse => "invalidResponse",
        TranscriptionErrorKind.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported transcription error kind."),
    };

    public static TranscriptionErrorKind? ParseTranscriptionErrorKind(string? value) => value switch
    {
        "networkOffline" => TranscriptionErrorKind.NetworkOffline,
        "timeout" => TranscriptionErrorKind.Timeout,
        "rateLimited" => TranscriptionErrorKind.RateLimited,
        "serverError" => TranscriptionErrorKind.ServerError,
        "authInvalid" => TranscriptionErrorKind.AuthInvalid,
        "quotaExceeded" => TranscriptionErrorKind.QuotaExceeded,
        "audioCorrupted" => TranscriptionErrorKind.AudioCorrupted,
        "invalidResponse" => TranscriptionErrorKind.InvalidResponse,
        "unknown" => TranscriptionErrorKind.Unknown,
        _ => null,
    };

    public static bool IsRetryable(this TranscriptionErrorKind kind) => kind switch
    {
        TranscriptionErrorKind.NetworkOffline
            or TranscriptionErrorKind.Timeout
            or TranscriptionErrorKind.RateLimited
            or TranscriptionErrorKind.ServerError
            or TranscriptionErrorKind.InvalidResponse
            or TranscriptionErrorKind.Unknown => true,
        TranscriptionErrorKind.AuthInvalid
            or TranscriptionErrorKind.QuotaExceeded
            or TranscriptionErrorKind.AudioCorrupted => false,
        _ => true,
    };

    public static string GetUserFacingSummary(this TranscriptionErrorKind kind) => kind switch
    {
        TranscriptionErrorKind.NetworkOffline => "目前離線，已保存音檔並將於恢復連線後自動補送。",
        TranscriptionErrorKind.Timeout => "轉錄逾時，已保存音檔並排程自動重試。",
        TranscriptionErrorKind.RateLimited => "請求頻率受限，已保存音檔並排程自動重試。",
        TranscriptionErrorKind.ServerError => "AI 服務暫時異常，已保存音檔並排程自動重試。",
        TranscriptionErrorKind.AuthInvalid => "API Key 無效或已過期，請前往設定更新後重新送出。",
        TranscriptionErrorKind.QuotaExceeded => "API 額度不足，請檢查帳單與配額後重新送出。",
        TranscriptionErrorKind.AudioCorrupted => "音檔損毀或無有效內容，請檢查麥克風設定。",
        TranscriptionErrorKind.InvalidResponse => "回傳格式異常，已保存音檔並排程自動重試。",
        TranscriptionErrorKind.Unknown => "發生未知錯誤，已保存音檔並排程自動重試。",
        _ => "發生未知錯誤，已保存音檔並排程自動重試。",
    };

    public static string ToWireValue(this SyncStatus status) => status switch
    {
        SyncStatus.LocalOnly => "localOnly",
        SyncStatus.PendingUpload => "pendingUpload",
        SyncStatus.Synced => "synced",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported sync status."),
    };

    public static SyncStatus? ParseSyncStatus(string? value) => value switch
    {
        "localOnly" => SyncStatus.LocalOnly,
        "pendingUpload" => SyncStatus.PendingUpload,
        "synced" => SyncStatus.Synced,
        _ => null,
    };
}

public sealed record RecordingRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public RecordingStatus Status { get; init; } = RecordingStatus.Recording;
    public string? AudioRelativePath { get; init; }
    public AudioFormat? AudioFormat { get; init; }
    public long AudioSizeBytes { get; init; }
    public double DurationSeconds { get; init; }
    public string? RawTranscript { get; init; }
    public string? PolishedText { get; init; }
    public IReadOnlyList<string> DetectedLanguages { get; init; } = Array.Empty<string>();
    public TranscriptionErrorKind? ErrorKind { get; init; }
    public string? ErrorMessage { get; init; }
    public int RetryCount { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }
    public string? MicDeviceName { get; init; }
    public string? TargetAppBundleId { get; init; }
    public string? ProviderId { get; init; }
    public int? LatencyMs { get; init; }
    public SyncStatus SyncStatus { get; init; } = SyncStatus.LocalOnly;
}

public sealed record DictionaryEntry
{
    [JsonPropertyName("id")]
    public Guid Id { get; init; } = Guid.NewGuid();

    [JsonPropertyName("term")]
    public required string Term { get; init; }

    [JsonPropertyName("hints")]
    public IReadOnlyList<string> Hints { get; init; } = Array.Empty<string>();

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("deletedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DeletedAt { get; init; }

    [JsonPropertyName("syncStatus")]
    public SyncStatus SyncStatus { get; init; } = SyncStatus.LocalOnly;
}

public sealed record TranscriptionRequest(
    ReadOnlyMemory<byte> AudioData,
    AudioFormat AudioFormat,
    IReadOnlyList<DictionaryEntry> DictionaryEntries,
    string ApiKey);

public sealed record TranscriptionResult(
    string RawTranscript,
    string PolishedText,
    IReadOnlyList<string> DetectedLanguages,
    string ProviderId,
    int LatencyMs);

public sealed class TranscriptionException : Exception
{
    public TranscriptionException()
        : this(TranscriptionErrorKind.Unknown, "Transcription failed.")
    {
    }

    public TranscriptionException(string message)
        : this(TranscriptionErrorKind.Unknown, message)
    {
    }

    public TranscriptionException(string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = TranscriptionErrorKind.Unknown;
    }

    public TranscriptionException(
        TranscriptionErrorKind kind,
        string message,
        int? httpStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        HttpStatusCode = httpStatusCode;
    }

    public TranscriptionErrorKind Kind { get; }
    public int? HttpStatusCode { get; }
}

public readonly record struct HotkeyTriggerKey(int VirtualKeyCode, string DisplayName)
{
    public const int RightAltVirtualKey = 0xA5;
    public const int RightCtrlVirtualKey = 0xA3;
    public const int LeftAltVirtualKey = 0xA4;
    public const int LeftCtrlVirtualKey = 0xA2;
    public const int EscapeVirtualKey = 0x1B;

    public static HotkeyTriggerKey RightAlt => new(RightAltVirtualKey, "Right Alt");
    public static HotkeyTriggerKey RightCtrl => new(RightCtrlVirtualKey, "Right Ctrl");

    public static HotkeyTriggerKey Custom(int virtualKeyCode, string? displayName = null) =>
        new(virtualKeyCode, string.IsNullOrWhiteSpace(displayName) ? $"VK_0x{virtualKeyCode:X2}" : displayName);
}

public enum HudStateKind
{
    Idle,
    Recording,
    Transcribing,
    Retrying,
    ActionRequired,
    Completed,
}

public sealed record HudState(
    HudStateKind Kind,
    Guid? RecordId = null,
    string? MicDeviceName = null,
    bool SilentInputWarning = false,
    TranscriptionErrorKind? ErrorKind = null,
    string? ErrorMessage = null,
    DateTimeOffset? NextRetryAt = null)
{
    public static HudState Idle() => new(HudStateKind.Idle);

    public static HudState Recording(Guid recordId, string? micDeviceName, bool silentInputWarning) =>
        new(HudStateKind.Recording, RecordId: recordId, MicDeviceName: micDeviceName, SilentInputWarning: silentInputWarning);

    public static HudState Transcribing(Guid recordId) =>
        new(HudStateKind.Transcribing, RecordId: recordId);

    public static HudState Retrying(
        Guid recordId,
        TranscriptionErrorKind errorKind,
        string errorMessage,
        DateTimeOffset? nextRetryAt) =>
        new(
            HudStateKind.Retrying,
            RecordId: recordId,
            ErrorKind: errorKind,
            ErrorMessage: errorMessage,
            NextRetryAt: nextRetryAt);

    public static HudState ActionRequired(Guid recordId, TranscriptionErrorKind errorKind, string errorMessage) =>
        new(HudStateKind.ActionRequired, RecordId: recordId, ErrorKind: errorKind, ErrorMessage: errorMessage);

    public static HudState Completed(Guid recordId) =>
        new(HudStateKind.Completed, RecordId: recordId);
}

public enum DeliveryEventKind
{
    Paste,
    ShowCopyPopup,
    BackgroundRetryCompleted,
    CancelledDiscarded,
    CancelledSaved,
    TranscriptionScheduledForRetry,
    TranscriptionActionRequired,
}

public sealed record DeliveryEvent(
    DeliveryEventKind Kind,
    RecordingRecord? Record = null,
    TranscriptionErrorKind? ErrorKind = null)
{
    public static DeliveryEvent Paste(RecordingRecord record) => new(DeliveryEventKind.Paste, record);
    public static DeliveryEvent ShowCopyPopup(RecordingRecord record) => new(DeliveryEventKind.ShowCopyPopup, record);
    public static DeliveryEvent BackgroundRetryCompleted(RecordingRecord record) =>
        new(DeliveryEventKind.BackgroundRetryCompleted, record);
    public static DeliveryEvent CancelledDiscarded() => new(DeliveryEventKind.CancelledDiscarded);
    public static DeliveryEvent CancelledSaved(RecordingRecord record) => new(DeliveryEventKind.CancelledSaved, record);
    public static DeliveryEvent TranscriptionScheduledForRetry(RecordingRecord record, TranscriptionErrorKind errorKind) =>
        new(DeliveryEventKind.TranscriptionScheduledForRetry, record, errorKind);
    public static DeliveryEvent TranscriptionActionRequired(RecordingRecord record, TranscriptionErrorKind errorKind) =>
        new(DeliveryEventKind.TranscriptionActionRequired, record, errorKind);
}
