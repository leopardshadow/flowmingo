using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Storage;

namespace Flowmingo.Core.Tests;

internal sealed class TempVaultDirectory : IDisposable
{
    public TempVaultDirectory()
    {
        RootPath = Path.Combine(Path.GetTempPath(), "flowmingo-win-tests", Guid.NewGuid().ToString("N"));
        DatabasePath = Path.Combine(RootPath, "flowmingo.sqlite");
        RecordingsDirectoryPath = Path.Combine(RootPath, "recordings");
        Directory.CreateDirectory(RootPath);
    }

    public string RootPath { get; }
    public string DatabasePath { get; }
    public string RecordingsDirectoryPath { get; }

    public SqliteRecordingVault CreateVault() => new(DatabasePath, RecordingsDirectoryPath);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}

internal sealed class FakeClock : IClock
{
    public FakeClock(DateTimeOffset? initialUtcNow = null, double initialMonotonicSeconds = 100.0)
    {
        UtcNow = initialUtcNow ?? new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        MonotonicSeconds = initialMonotonicSeconds;
    }

    public DateTimeOffset UtcNow { get; set; }
    public double MonotonicSeconds { get; set; }

    public void Advance(TimeSpan delta)
    {
        UtcNow = UtcNow.Add(delta);
        MonotonicSeconds += delta.TotalSeconds;
    }
}

internal sealed class FakeAudioCaptureEngine : IAudioCaptureEngine
{
    private string? _activeFilePath;

    public int StartPreRollCount { get; private set; }
    public int DiscardPreRollCount { get; private set; }
    public string? MicDeviceName { get; set; } = "USB Studio Mic";
    public double NextDurationSeconds { get; set; } = 3.2;
    public bool WriteValidWavOnStop { get; set; } = true;
    public bool WriteZeroByteFileOnStop { get; set; }
    public bool SkipCreatingFileOnStop { get; set; }
    public Exception? StartRecordingException { get; set; }
    public byte[]? CustomFileBytes { get; set; }

    public Task StartPreRollAsync(CancellationToken cancellationToken = default)
    {
        StartPreRollCount++;
        return Task.CompletedTask;
    }

    public Task DiscardPreRollAsync(CancellationToken cancellationToken = default)
    {
        DiscardPreRollCount++;
        return Task.CompletedTask;
    }

    public async Task<AudioCaptureStartInfo> StartRecordingAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (StartRecordingException is not null)
        {
            throw StartRecordingException;
        }

        _activeFilePath = filePath;
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Simulate Write-Ahead streaming: create placeholder WAV immediately on start.
        if (!SkipCreatingFileOnStop && !WriteZeroByteFileOnStop && WriteValidWavOnStop)
        {
            await using FileStream stream = File.Create(filePath);
            WavHeaderHelper.WritePlaceholderHeader(stream);
            byte[] initialPcm = new byte[640];
            Array.Fill<byte>(initialPcm, 0x22);
            await stream.WriteAsync(initialPcm, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        return new AudioCaptureStartInfo(MicDeviceName);
    }

    public Task<AudioCaptureStopInfo> StopRecordingAsync(CancellationToken cancellationToken = default) =>
        FinalizeActiveFileAsync(cancellationToken);

    public Task<AudioCaptureStopInfo> CancelRecordingAsync(CancellationToken cancellationToken = default) =>
        FinalizeActiveFileAsync(cancellationToken);

    private async Task<AudioCaptureStopInfo> FinalizeActiveFileAsync(CancellationToken cancellationToken)
    {
        string? path = _activeFilePath;
        _activeFilePath = null;

        if (string.IsNullOrEmpty(path) || SkipCreatingFileOnStop)
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                File.Delete(path);
            }

            return new AudioCaptureStopInfo(NextDurationSeconds, 0);
        }

        if (WriteZeroByteFileOnStop)
        {
            await File.WriteAllBytesAsync(path, Array.Empty<byte>(), cancellationToken);
            return new AudioCaptureStopInfo(NextDurationSeconds, 0);
        }

        if (CustomFileBytes is not null)
        {
            await File.WriteAllBytesAsync(path, CustomFileBytes, cancellationToken);
            return new AudioCaptureStopInfo(NextDurationSeconds, CustomFileBytes.Length);
        }

        if (WriteValidWavOnStop)
        {
            WavHeaderHelper.FinalizeHeader(path);
            long length = new FileInfo(path).Length;
            return new AudioCaptureStopInfo(NextDurationSeconds, length);
        }

        byte[] fallback = [1, 2, 3, 4, 5, 6, 7, 8];
        await File.WriteAllBytesAsync(path, fallback, cancellationToken);
        return new AudioCaptureStopInfo(NextDurationSeconds, fallback.Length);
    }
}

internal sealed class FakeAudioCompressor : IAudioCompressor
{
    public int CallCount { get; private set; }
    public bool ShouldFail { get; set; }
    public bool ProduceZeroByteFile { get; set; }
    public byte[] OutputBytes { get; set; } = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70];

    public async Task CompressToM4aAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        if (ShouldFail)
        {
            throw new IOException("Simulated Media Foundation compression failure");
        }

        if (ProduceZeroByteFile)
        {
            await File.WriteAllBytesAsync(destinationPath, Array.Empty<byte>(), cancellationToken);
            return;
        }

        await File.WriteAllBytesAsync(destinationPath, OutputBytes, cancellationToken);
    }
}

internal sealed class FakeFocusDetector : IFocusDetector
{
    public FocusContext CurrentFocus { get; set; } = new(IsTextInputFocused: true, TargetAppId: "notepad.exe:1001");

    public Task<FocusContext> GetCurrentFocusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CurrentFocus);
}

internal sealed class FakeTextInserter : ITextInserter
{
    public List<string> InsertedTexts { get; } = [];
    public Exception? NextException { get; set; }
    public Func<string, Task>? OnInsertAsync { get; set; }

    public async Task InsertTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (OnInsertAsync is not null)
        {
            await OnInsertAsync(text);
        }

        if (NextException is not null)
        {
            throw NextException;
        }

        InsertedTexts.Add(text);
    }
}

internal sealed class FakeApiKeyProvider : IApiKeyProvider
{
    public string? ApiKey { get; set; } = "test-gemini-api-key";

    public Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(ApiKey);
}

internal sealed class FakeTranscriptionProvider : ITranscriptionProvider
{
    public string ProviderId => "gemini-flash";
    public List<TranscriptionRequest> ReceivedRequests { get; } = [];
    public Func<TranscriptionRequest, Task<TranscriptionResult>> Handler { get; set; } =
        _ => Task.FromResult(new TranscriptionResult(
            RawTranscript: "呃 明天下午三點 不對 四點開會",
            PolishedText: "明天下午 4 點開會。",
            DetectedLanguages: ["zh-TW"],
            ProviderId: "gemini-flash",
            LatencyMs: 180));

    public async Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        ReceivedRequests.Add(request);
        return await Handler(request);
    }
}

internal sealed class FakeHttpClientAdapter : IHttpClientAdapter
{
    public List<HttpRequestData> SentRequests { get; } = [];
    public Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> Handler { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseData(200, ReadOnlyMemory<byte>.Empty));

    public async Task<HttpResponseData> SendAsync(
        HttpRequestData request,
        CancellationToken cancellationToken = default)
    {
        SentRequests.Add(request);
        return await Handler(request, cancellationToken);
    }
}
