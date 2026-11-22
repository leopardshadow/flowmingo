using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Storage;
using Flowmingo.WinKit.Audio;
using Flowmingo.WinKit.Delivery;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class AudioCompressionAndSwapE2ETests
{
    [Fact]
    public async Task SafeAudioCompressor_EncodesToTmpM4a_Promotes_UpdatesDbFirst_DeletesWavLast()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));

        Guid recordId = Guid.NewGuid();
        string wavRelative = $"{recordId:D}.wav";
        string wavFull = vault.GetAudioFilePath(wavRelative);
        WavHeaderHelper.SynthesizeSpeechLikeWav(wavFull, durationSeconds: 1.0);

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = recordId,
            Status = RecordingStatus.Completed,
            AudioRelativePath = wavRelative,
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = new FileInfo(wavFull).Length,
            DurationSeconds = 1.0,
            PolishedText = "測試成功。",
        });

        string? observedDestination = null;
        var compressor = new SafeAudioCompressor(async (src, dst, ct) =>
        {
            observedDestination = dst;
            Assert.Equal(wavFull, src);
            Assert.EndsWith(".tmp.m4a", dst, StringComparison.OrdinalIgnoreCase);
            await File.WriteAllBytesAsync(dst, "FAKE-AAC-M4A-PAYLOAD-123456"u8.ToArray(), ct);
        });

        AudioCompressionSwapResult result = await compressor.CompressAndSwapAsync(vault, recordId);

        Assert.True(result.Succeeded);
        Assert.False(result.UsedFallbackWav);
        Assert.NotNull(observedDestination);
        Assert.False(File.Exists(observedDestination));
        Assert.False(File.Exists(wavFull));

        string finalM4a = vault.GetAudioFilePath($"{recordId:D}.m4a");
        Assert.True(File.Exists(finalM4a));
        Assert.Equal($"{recordId:D}.m4a", result.Record.AudioRelativePath);
        Assert.Equal(AudioFormat.M4a, result.Record.AudioFormat);
        Assert.True(result.Record.AudioSizeBytes > 0);

        RecordingRecord? dbRecord = await vault.GetRecordingAsync(recordId);
        Assert.NotNull(dbRecord);
        Assert.Equal($"{recordId:D}.m4a", dbRecord.AudioRelativePath);
        Assert.Equal(AudioFormat.M4a, dbRecord.AudioFormat);
    }

    [Fact]
    public async Task SafeAudioCompressor_WhenEncoderThrows_CleansTmpAndKeepsOriginalWavUntouched()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));

        Guid recordId = Guid.NewGuid();
        string wavRelative = $"{recordId:D}.wav";
        string wavFull = vault.GetAudioFilePath(wavRelative);
        WavHeaderHelper.SynthesizeSpeechLikeWav(wavFull, durationSeconds: 0.8);
        byte[] originalWavBytes = await File.ReadAllBytesAsync(wavFull);

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = recordId,
            Status = RecordingStatus.Completed,
            AudioRelativePath = wavRelative,
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = originalWavBytes.Length,
            DurationSeconds = 0.8,
        });

        var compressor = new SafeAudioCompressor(async (_, dst, ct) =>
        {
            await File.WriteAllBytesAsync(dst, "PARTIAL"u8.ToArray(), ct);
            throw new InvalidOperationException("Media Foundation encoder failed");
        });

        AudioCompressionSwapResult result = await compressor.CompressAndSwapAsync(vault, recordId);

        Assert.False(result.Succeeded);
        Assert.True(result.UsedFallbackWav);
        Assert.False(File.Exists(vault.GetAudioFilePath($"{recordId:D}.tmp.m4a")));
        Assert.False(File.Exists(vault.GetAudioFilePath($"{recordId:D}.m4a")));
        Assert.True(File.Exists(wavFull));
        Assert.Equal(originalWavBytes, await File.ReadAllBytesAsync(wavFull));

        RecordingRecord? dbRecord = await vault.GetRecordingAsync(recordId);
        Assert.NotNull(dbRecord);
        Assert.Equal(wavRelative, dbRecord.AudioRelativePath);
        Assert.Equal(AudioFormat.Wav, dbRecord.AudioFormat);
    }

    [Fact]
    public async Task SafeAudioCompressor_WhenEncoderProducesZeroByteFile_FallsBackToWavAndDictationStillSucceeds()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));

        var compressor = new SafeAudioCompressor(async (_, dst, ct) =>
        {
            await File.WriteAllBytesAsync(dst, Array.Empty<byte>(), ct);
        });

        var capture = new FakeWinAudioCaptureEngine { NextDurationSeconds = 1.2 };
        var focus = new FakeWinFocusDetector();
        var clipboard = new FakeClipboardAdapter();
        var simulator = new FakeInputSimulator(clipboard);
        var paster = new TransientClipboardPaster(clipboard, simulator, focus.GetFocusSnapshotAsync, restoreClipboard: true, restoreDelay: TimeSpan.Zero);
        var provider = new FakeTranscriptionProvider();
        var apiKeyStore = new FakeApiKeyProvider("test-key");

        var deps = new DictationCoordinatorDependencies(
            vault: vault,
            provider: provider,
            audioCapture: capture,
            focusDetector: focus,
            textInserter: paster,
            apiKeyProvider: apiKeyStore,
            audioCompressor: compressor);

        using var coordinator = new DictationCoordinator(deps);
        RecordingRecord started = await coordinator.StartRecordingAsync();
        RecordingRecord completed = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.Completed, completed.Status);
        Assert.Equal(AudioFormat.Wav, completed.AudioFormat);
        Assert.Equal($"{started.Id:D}.wav", completed.AudioRelativePath);
        Assert.Single(provider.Requests);
        Assert.Equal(AudioFormat.Wav, provider.Requests[0].AudioFormat);
        Assert.False(File.Exists(vault.GetAudioFilePath($"{started.Id:D}.tmp.m4a")));
        Assert.True(File.Exists(vault.GetAudioFilePath($"{started.Id:D}.wav")));
    }

    private sealed class FakeApiKeyProvider(string key) : IApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(key);
    }
}
