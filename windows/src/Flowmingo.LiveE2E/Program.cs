using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Storage;

namespace Flowmingo.LiveE2E;

internal static class Program
{
    public static async Task<int> Main()
    {
        string? apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            await Console.Error.WriteLineAsync("Error: GEMINI_API_KEY environment variable is required.");
            await Console.Error.WriteLineAsync("Usage: GEMINI_API_KEY=\"your-key\" dotnet run --project src/Flowmingo.LiveE2E");
            return 1;
        }

        string model = Environment.GetEnvironmentVariable("GEMINI_MODEL")?.Trim() is { Length: > 0 } configuredModel
            ? configuredModel
            : GeminiAudioProvider.DefaultModel;

        string? customAudioPath = Environment.GetEnvironmentVariable("FLOWMINGO_E2E_AUDIO")?.Trim();
        string tempVaultRoot = Path.Combine(Path.GetTempPath(), "flowmingo-live-e2e", Guid.NewGuid().ToString("N"));
        string databasePath = Path.Combine(tempVaultRoot, "flowmingo.sqlite");
        string recordingsDir = Path.Combine(tempVaultRoot, "recordings");
        Directory.CreateDirectory(tempVaultRoot);

        try
        {
            (string audioSourcePath, AudioFormat audioFormat, double durationSeconds) =
                await ResolveOrSynthesizeAudioAsync(customAudioPath, tempVaultRoot);

            Console.WriteLine($"[LiveE2E] Model       : {model}");
            Console.WriteLine($"[LiveE2E] Audio       : {audioSourcePath} ({audioFormat.ToWireValue()}, {durationSeconds:F2}s)");
            Console.WriteLine($"[LiveE2E] Temp Vault  : {tempVaultRoot}");

            using var vault = new SqliteRecordingVault(databasePath, recordingsDir);
            VaultPragmaInfo pragma = await vault.GetPragmaInfoAsync();
            Console.WriteLine($"[LiveE2E] SQLite      : journal_mode={pragma.JournalMode}, synchronous={pragma.Synchronous}");

            await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
            {
                Term = "Flowmingo",
                Hints = ["佛羅明哥", "flow mingo"],
                Note = "Voice dictation app name",
                Enabled = true,
            });

            using var httpClient = new SystemHttpClientAdapter();
            var provider = new GeminiAudioProvider(httpClient, model: model);
            var capture = new FileBackedCaptureEngine(audioSourcePath, durationSeconds);
            var focusDetector = new NoInputFocusDetector();
            var textInserter = new NoOpTextInserter();
            var apiKeyProvider = new StaticApiKeyProvider(apiKey);

            var deps = new DictationCoordinatorDependencies(
                vault: vault,
                provider: provider,
                audioCapture: capture,
                focusDetector: focusDetector,
                textInserter: textInserter,
                apiKeyProvider: apiKeyProvider,
                recordingAudioFormat: audioFormat);

            using var coordinator = new DictationCoordinator(deps);
            _ = await coordinator.BootstrapAsync();

            RecordingRecord started = await coordinator.StartRecordingAsync();
            RecordingRecord completed = await coordinator.StopRecordingAndTranscribeAsync();

            RecordingRecord? persisted = await vault.GetRecordingAsync(started.Id);
            if (persisted is null)
            {
                await Console.Error.WriteLineAsync("[LiveE2E] FAIL: Record was not persisted in SQLiteRecordingVault.");
                return 2;
            }

            Console.WriteLine($"[LiveE2E] Record ID   : {persisted.Id}");
            Console.WriteLine($"[LiveE2E] Status      : {persisted.Status.ToWireValue()}");
            Console.WriteLine($"[LiveE2E] Latency     : {persisted.LatencyMs?.ToString(CultureInfo.InvariantCulture) ?? "N/A"} ms");
            Console.WriteLine($"[LiveE2E] Languages   : [{string.Join(", ", persisted.DetectedLanguages)}]");
            Console.WriteLine($"[LiveE2E] Raw         : {persisted.RawTranscript ?? "(null)"}");
            Console.WriteLine($"[LiveE2E] Polished    : {persisted.PolishedText ?? "(null)"}");

            if (persisted.Status != RecordingStatus.Completed)
            {
                await Console.Error.WriteLineAsync($"[LiveE2E] FAIL: Expected status 'completed', got '{persisted.Status.ToWireValue()}' ({persisted.ErrorKind?.ToWireValue()}: {persisted.ErrorMessage}).");
                return 3;
            }

            Console.WriteLine("[LiveE2E] PASS: Real Gemini API transcription persisted and verified in SQLite WAL vault.");
            return 0;
        }
        finally
        {
            TryDeleteDirectory(tempVaultRoot);
        }
    }

    private static async Task<(string Path, AudioFormat Format, double DurationSeconds)> ResolveOrSynthesizeAudioAsync(
        string? customAudioPath,
        string workingDirectory)
    {
        if (!string.IsNullOrEmpty(customAudioPath))
        {
            if (!File.Exists(customAudioPath))
            {
                throw new FileNotFoundException($"FLOWMINGO_E2E_AUDIO file not found: {customAudioPath}", customAudioPath);
            }

            AudioFormat format = FlowmingoEnumExtensions.ParseAudioFormat(Path.GetExtension(customAudioPath))
                ?? throw new InvalidOperationException($"Unsupported audio extension for FLOWMINGO_E2E_AUDIO: {customAudioPath}");
            double duration = format == AudioFormat.Wav
                ? WavHeaderHelper.ReadWavInfo(customAudioPath)?.DurationSeconds ?? 1.0
                : 1.0;
            return (customAudioPath, format, duration);
        }

        string synthPath = Path.Combine(workingDirectory, "synthesized-e2e.wav");
        if (OperatingSystem.IsWindows() && await TrySynthesizeWindowsSpeechWavAsync(synthPath))
        {
            WavFileInfo? speechInfo = WavHeaderHelper.ReadWavInfo(synthPath);
            if (speechInfo is not null && speechInfo.DataSizeBytes > 0)
            {
                return (synthPath, AudioFormat.Wav, speechInfo.DurationSeconds);
            }
        }

        WavFileInfo wavInfo = WavHeaderHelper.SynthesizeSpeechLikeWav(synthPath, durationSeconds: 1.5);
        return (synthPath, AudioFormat.Wav, wavInfo.DurationSeconds);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Best-effort optional Windows SpeechSynthesizer invocation with deterministic PCM WAV fallback.")]
    private static async Task<bool> TrySynthesizeWindowsSpeechWavAsync(string outputPath)
    {
        try
        {
            string escapedPath = outputPath.Replace("'", "''", StringComparison.Ordinal);
            string script =
                "Add-Type -AssemblyName System.Speech; "
                + "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
                + $"$s.SetOutputToWaveFile('{escapedPath}'); "
                + "$s.Speak('Testing Flowmingo dictation pipeline on Windows.'); "
                + "$s.Dispose();";

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell",
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(cts.Token);
            return process.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > WavHeaderHelper.HeaderSizeBytes;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private sealed class FileBackedCaptureEngine(string sourceAudioPath, double durationSeconds) : IAudioCaptureEngine
    {
        private string? _targetPath;

        public Task StartPreRollAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DiscardPreRollAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AudioCaptureStartInfo> StartRecordingAsync(string filePath, CancellationToken cancellationToken = default)
        {
            _targetPath = filePath;
            string? parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(sourceAudioPath, filePath, overwrite: true);
            return Task.FromResult(new AudioCaptureStartInfo("LiveE2E Virtual Mic"));
        }

        public Task<AudioCaptureStopInfo> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            long size = !string.IsNullOrEmpty(_targetPath) && File.Exists(_targetPath)
                ? new FileInfo(_targetPath).Length
                : 0;
            return Task.FromResult(new AudioCaptureStopInfo(durationSeconds, size));
        }

        public Task<AudioCaptureStopInfo> CancelRecordingAsync(CancellationToken cancellationToken = default) =>
            StopRecordingAsync(cancellationToken);
    }

    private sealed class NoInputFocusDetector : IFocusDetector
    {
        public Task<FocusContext> GetCurrentFocusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new FocusContext(IsTextInputFocused: false, TargetAppId: "Flowmingo.LiveE2E"));
    }

    private sealed class NoOpTextInserter : ITextInserter
    {
        public Task InsertTextAsync(string text, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StaticApiKeyProvider(string apiKey) : IApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(apiKey);
    }
}
