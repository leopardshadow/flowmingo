using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.WinKit.Audio;
using Flowmingo.WinKit.Delivery;
using Flowmingo.WinKit.Settings;

namespace Flowmingo.Win.Tests;

internal sealed class TempTestDirectory : IDisposable
{
    public TempTestDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "flowmingo-win-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) =>
        System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }
}

internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    public double MonotonicSeconds { get; set; } = 100.0;

    public void Advance(TimeSpan delta)
    {
        UtcNow += delta;
        MonotonicSeconds += delta.TotalSeconds;
    }
}

internal sealed class FakeClipboardAdapter : IClipboardAdapter
{
    public string? CurrentText { get; set; }
    public List<string> Operations { get; } = [];

    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        Operations.Add($"GET:{CurrentText ?? "<null>"}");
        return Task.FromResult(CurrentText);
    }

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        CurrentText = text;
        Operations.Add($"SET:{text}");
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        CurrentText = null;
        Operations.Add("CLEAR");
        return Task.CompletedTask;
    }
}

internal sealed class FakeInputSimulator : IInputSimulator
{
    private readonly FakeClipboardAdapter? _clipboard;

    public FakeInputSimulator(FakeClipboardAdapter? clipboard = null)
    {
        _clipboard = clipboard;
    }

    public int CtrlVCount { get; private set; }
    public List<string?> ClipboardAtCtrlV { get; } = [];
    public Exception? ThrowOnSend { get; set; }

    public Task SendCtrlVAsync(CancellationToken cancellationToken = default)
    {
        if (ThrowOnSend is not null)
        {
            throw ThrowOnSend;
        }

        CtrlVCount++;
        ClipboardAtCtrlV.Add(_clipboard?.CurrentText);
        _clipboard?.Operations.Add("CTRL+V");
        return Task.CompletedTask;
    }
}

internal sealed class FakeWinFocusDetector : IWinFocusDetector
{
    public WinFocusSnapshot CurrentSnapshot { get; set; } = new(
        IsTextInputFocused: true,
        TargetAppId: "notepad.exe:0x1000",
        ForegroundWindowHandle: 0x1000,
        ForegroundProcessId: 4242,
        IsTargetElevated: false);

    public Task<WinFocusSnapshot> GetFocusSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CurrentSnapshot);

    public Task<FocusContext> GetCurrentFocusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new FocusContext(CurrentSnapshot.IsTextInputFocused, CurrentSnapshot.TargetAppId));
}

internal sealed class FakeWinAudioCaptureEngine : IWinAudioCaptureEngine
{
    private string? _activeFilePath;

    public event EventHandler<AudioMeterEventArgs>? MeterUpdated;

    public List<AudioInputDevice> Microphones { get; } =
    [
        new("mic-default", "Built-in Array Mic", IsDefault: true),
        new("mic-usb", "USB Yeti Mic", IsDefault: false),
    ];

    public string? SelectedMicrophoneId { get; private set; }
    public double NextDurationSeconds { get; set; } = 3.2;
    public int PreRollStartCount { get; private set; }
    public int PreRollDiscardCount { get; private set; }
    public List<string?> SwitchedMicrophoneIds { get; } = [];
    public bool IsRecording => _activeFilePath is not null;

    public IReadOnlyList<AudioInputDevice> GetAvailableMicrophones() => Microphones.ToArray();

    public void SelectMicrophone(string? deviceId) => SelectedMicrophoneId = deviceId;

    public Task StartPreRollAsync(CancellationToken cancellationToken = default)
    {
        PreRollStartCount++;
        return Task.CompletedTask;
    }

    public Task DiscardPreRollAsync(CancellationToken cancellationToken = default)
    {
        PreRollDiscardCount++;
        return Task.CompletedTask;
    }

    public Task<AudioCaptureStartInfo> StartRecordingAsync(string filePath, CancellationToken cancellationToken = default)
    {
        _activeFilePath = filePath;
        WavHeaderHelper.SynthesizeSpeechLikeWav(filePath, Math.Max(0.25, NextDurationSeconds));
        return Task.FromResult(new AudioCaptureStartInfo(ResolveMicName(SelectedMicrophoneId)));
    }

    public Task<AudioCaptureStopInfo> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        long size = _activeFilePath is not null && File.Exists(_activeFilePath)
            ? new FileInfo(_activeFilePath).Length
            : 0;
        _activeFilePath = null;
        return Task.FromResult(new AudioCaptureStopInfo(NextDurationSeconds, size));
    }

    public Task<AudioCaptureStopInfo> CancelRecordingAsync(CancellationToken cancellationToken = default) =>
        StopRecordingAsync(cancellationToken);

    public Task<string> SwitchActiveMicrophoneAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        SelectedMicrophoneId = deviceId;
        SwitchedMicrophoneIds.Add(deviceId);
        return Task.FromResult(ResolveMicName(deviceId));
    }

    public void EmitMeter(float rmsDbfs, double timestampSeconds) =>
        MeterUpdated?.Invoke(this, new AudioMeterEventArgs(
            rmsDbfs,
            SilentMicWatchdog.NormalizeLevel(rmsDbfs),
            timestampSeconds));

    private string ResolveMicName(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            AudioInputDevice? match = Microphones.FirstOrDefault(m =>
                string.Equals(m.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match.Name;
            }
        }

        return Microphones.FirstOrDefault(m => m.IsDefault)?.Name ?? "系統預設麥克風";
    }
}

internal sealed class FakeTranscriptionProvider : ITranscriptionProvider
{
    public string ProviderId => "fake-gemini";
    public Func<TranscriptionRequest, CancellationToken, Task<TranscriptionResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new TranscriptionResult(
            RawTranscript: "嗯 明天下午兩點開會",
            PolishedText: "明天下午兩點開會。",
            DetectedLanguages: ["zh-TW"],
            ProviderId: "fake-gemini",
            LatencyMs: 120));

    public List<TranscriptionRequest> Requests { get; } = [];

    public Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Handler(request, cancellationToken);
    }
}

internal sealed class FakeHttpClientAdapter : IHttpClientAdapter
{
    public Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> Handler { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseData(200, "{}"u8.ToArray()));

    public List<HttpRequestData> Requests { get; } = [];

    public Task<HttpResponseData> SendAsync(
        HttpRequestData request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Handler(request, cancellationToken);
    }
}

internal sealed class FakeDataProtector : IDataProtector
{
    private const byte XorMask = 0x5A;

    public byte[] Protect(byte[] plaintext)
    {
        byte[] output = new byte[plaintext.Length];
        for (int i = 0; i < plaintext.Length; i++)
        {
            output[i] = (byte)(plaintext[i] ^ XorMask);
        }

        return output;
    }

    public byte[] Unprotect(byte[] ciphertext) => Protect(ciphertext);
}

internal sealed class FakeNetworkMonitor : INetworkMonitor
{
    public event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;

    public bool IsOnline { get; private set; } = true;
    public bool Started { get; private set; }

    public void StartMonitoring() => Started = true;

    public void StopMonitoring() => Started = false;

    public void SetConnectivity(NetworkConnectivity connectivity)
    {
        IsOnline = connectivity == NetworkConnectivity.Online;
        ConnectivityChanged?.Invoke(this, new ConnectivityChangedEventArgs(connectivity));
    }

    public void Dispose() => StopMonitoring();
}

internal sealed class FakeStartupRegistrationService : IStartupRegistrationService
{
    public bool Enabled { get; private set; }
    public int SetCalls { get; private set; }

    public bool IsEnabled() => Enabled;

    public void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        SetCalls++;
    }
}
