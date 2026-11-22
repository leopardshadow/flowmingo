using System.Diagnostics;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.Core.Storage;

namespace Flowmingo.Core.Coordinator;

public sealed record AudioCaptureStartInfo(string? MicDeviceName = null);

public sealed record AudioCaptureStopInfo(double DurationSeconds, long FileSizeBytes);

public interface IAudioCaptureEngine
{
    Task StartPreRollAsync(CancellationToken cancellationToken = default);
    Task DiscardPreRollAsync(CancellationToken cancellationToken = default);
    Task<AudioCaptureStartInfo> StartRecordingAsync(string filePath, CancellationToken cancellationToken = default);
    Task<AudioCaptureStopInfo> StopRecordingAsync(CancellationToken cancellationToken = default);
    Task<AudioCaptureStopInfo> CancelRecordingAsync(CancellationToken cancellationToken = default);
}

public interface IAudioCompressor
{
    Task CompressToM4aAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);
}

public sealed record FocusContext(bool IsTextInputFocused, string? TargetAppId = null);

public interface IFocusDetector
{
    Task<FocusContext> GetCurrentFocusAsync(CancellationToken cancellationToken = default);
}

public interface ITextInserter
{
    Task InsertTextAsync(string text, CancellationToken cancellationToken = default);
}

public interface IApiKeyProvider
{
    Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    double MonotonicSeconds { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public double MonotonicSeconds =>
        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}

public sealed class DictationCoordinatorDependencies
{
    public DictationCoordinatorDependencies(
        IRecordingVault vault,
        ITranscriptionProvider provider,
        IAudioCaptureEngine audioCapture,
        IFocusDetector focusDetector,
        ITextInserter textInserter,
        IApiKeyProvider apiKeyProvider,
        IAudioCompressor? audioCompressor = null,
        IClock? clock = null,
        ProactiveRetryPolicy? retryPolicy = null,
        double cancelSaveThresholdSeconds = 2.0,
        AudioFormat recordingAudioFormat = AudioFormat.Wav,
        HotkeyTriggerKey? triggerKey = null)
    {
        Vault = vault ?? throw new ArgumentNullException(nameof(vault));
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        AudioCapture = audioCapture ?? throw new ArgumentNullException(nameof(audioCapture));
        FocusDetector = focusDetector ?? throw new ArgumentNullException(nameof(focusDetector));
        TextInserter = textInserter ?? throw new ArgumentNullException(nameof(textInserter));
        ApiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
        AudioCompressor = audioCompressor;
        Clock = clock ?? new SystemClock();
        RetryPolicy = retryPolicy ?? new ProactiveRetryPolicy();
        CancelSaveThresholdSeconds = cancelSaveThresholdSeconds;
        RecordingAudioFormat = recordingAudioFormat;
        TriggerKey = triggerKey ?? HotkeyTriggerKey.RightAlt;
    }

    public IRecordingVault Vault { get; }
    public ITranscriptionProvider Provider { get; }
    public IAudioCaptureEngine AudioCapture { get; }
    public IAudioCompressor? AudioCompressor { get; }
    public IFocusDetector FocusDetector { get; }
    public ITextInserter TextInserter { get; }
    public IApiKeyProvider ApiKeyProvider { get; }
    public IClock Clock { get; }
    public ProactiveRetryPolicy RetryPolicy { get; }
    public double CancelSaveThresholdSeconds { get; }
    public AudioFormat RecordingAudioFormat { get; }
    public HotkeyTriggerKey TriggerKey { get; }
}
