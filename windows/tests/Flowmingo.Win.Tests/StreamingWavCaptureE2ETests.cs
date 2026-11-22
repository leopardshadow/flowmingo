using Flowmingo.Core.Audio;
using Flowmingo.Core.Models;
using Flowmingo.Core.Storage;
using Flowmingo.WinKit.Audio;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class StreamingWavCaptureE2ETests
{
    [Fact]
    public void StreamingWavFileWriter_PrependsPreRoll_FlushesPeriodically_AndProducesValid16kHzMonoPcmWav()
    {
        using var temp = new TempTestDirectory();
        string wavPath = temp.Combine("capture.wav");

        PreRollRingBuffer preRoll = PreRollRingBuffer.ForDuration(durationMilliseconds: 250);
        byte[] preRollChunk = CreateDeterministicPcm(sampleCount: 1600, seed: 10); // 100ms (3200 bytes)
        preRoll.Write(preRollChunk);

        byte[] liveChunk1 = CreateDeterministicPcm(sampleCount: 4000, seed: 20); // 250ms (8000 bytes)
        byte[] liveChunk2 = CreateDeterministicPcm(sampleCount: 4000, seed: 30); // 250ms (8000 bytes)
        byte[] liveChunk3 = CreateDeterministicPcm(sampleCount: 6400, seed: 40); // 400ms (12800 bytes)

        WavFileInfo finalizedInfo;
        int flushCount;
        using (var writer = new StreamingWavFileWriter(wavPath, flushThresholdBytes: 8000))
        {
            writer.WritePreRoll(preRoll);
            writer.WritePcm(liveChunk1);
            writer.WritePcm(liveChunk2);
            writer.WritePcm(liveChunk3);
            flushCount = writer.DiskFlushCount;
            finalizedInfo = writer.FinalizeFile();
            Assert.True(writer.IsFinalized);
        }

        Assert.Equal(0, preRoll.Count);
        Assert.True(flushCount >= 3, $"Expected periodic flushes >= 3, actual {flushCount}.");

        long expectedDataBytes = preRollChunk.Length + liveChunk1.Length + liveChunk2.Length + liveChunk3.Length;
        Assert.Equal(16_000, finalizedInfo.SampleRate);
        Assert.Equal(1, finalizedInfo.Channels);
        Assert.Equal(16, finalizedInfo.BitsPerSample);
        Assert.Equal(expectedDataBytes, finalizedInfo.DataSizeBytes);
        Assert.InRange(finalizedInfo.DurationSeconds, 0.99, 1.01);

        WavFileInfo? readBack = WavHeaderHelper.ReadWavInfo(wavPath);
        Assert.NotNull(readBack);
        Assert.Equal(expectedDataBytes, readBack.DataSizeBytes);

        byte[] allBytes = File.ReadAllBytes(wavPath);
        Assert.Equal(WavHeaderHelper.HeaderSizeBytes + expectedDataBytes, allBytes.Length);

        byte[] expectedPcm = [.. preRollChunk, .. liveChunk1, .. liveChunk2, .. liveChunk3];
        Assert.Equal(expectedPcm, allBytes[WavHeaderHelper.HeaderSizeBytes..]);
    }

    [Fact]
    public async Task SimulatedCrashWithoutFinalize_RepairsHeaderAndVaultRecoversExactPcm()
    {
        using var temp = new TempTestDirectory();
        string dbPath = temp.Combine("flowmingo.sqlite");
        string recordingsDir = temp.Combine("recordings");
        using var vault = new SqliteRecordingVault(dbPath, recordingsDir);

        Guid recordId = Guid.NewGuid();
        string relativePath = $"{recordId:D}.wav";
        string wavPath = vault.GetAudioFilePath(relativePath);

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = recordId,
            Status = RecordingStatus.Recording,
            AudioRelativePath = relativePath,
            AudioFormat = AudioFormat.Wav,
            MicDeviceName = "USB Mic",
        });

        byte[] preRollBytes = CreateDeterministicPcm(sampleCount: 1600, seed: 5);
        byte[] spokenBytes = CreateDeterministicPcm(sampleCount: 14_400, seed: 77); // 900ms

        var preRoll = PreRollRingBuffer.ForDuration(300);
        preRoll.Write(preRollBytes);

        // Simulate abrupt process kill: write PCM and flush to disk, then close WITHOUT FinalizeFile().
        using (var writer = new StreamingWavFileWriter(wavPath, flushThresholdBytes: 4096))
        {
            writer.WritePreRoll(preRoll);
            writer.WritePcm(spokenBytes);
            writer.FlushToDisk();
            Assert.False(writer.IsFinalized);
        }

        // Before recovery, header still has placeholder 0-byte data chunk length.
        WavFileInfo? preRepair = WavHeaderHelper.ReadWavInfo(wavPath);
        Assert.NotNull(preRepair);
        Assert.Equal(0, preRepair.DataSizeBytes);

        // Startup crash recovery repairs header and transitions record to RetryingScheduled.
        DateTimeOffset recoveryTime = new(2026, 5, 1, 12, 30, 0, TimeSpan.Zero);
        CrashRecoveryReport report = await vault.RecoverOnStartupAsync(recoveryTime);

        Assert.Contains(recordId, report.RescuedRecordingIds);
        Assert.Empty(report.CorruptedRecordingIds);

        RecordingRecord? rescued = await vault.GetRecordingAsync(recordId);
        Assert.NotNull(rescued);
        Assert.Equal(RecordingStatus.RetryingScheduled, rescued.Status);
        Assert.Equal(recoveryTime, rescued.NextRetryAt);
        Assert.InRange(rescued.DurationSeconds, 0.99, 1.01);

        WavFileInfo? repairedInfo = WavHeaderHelper.ReadWavInfo(wavPath);
        Assert.NotNull(repairedInfo);
        byte[] expectedPcm = [.. preRollBytes, .. spokenBytes];
        Assert.Equal(expectedPcm.Length, repairedInfo.DataSizeBytes);

        byte[] diskBytes = await File.ReadAllBytesAsync(wavPath);
        Assert.Equal(expectedPcm, diskBytes[WavHeaderHelper.HeaderSizeBytes..]);
    }

    private static byte[] CreateDeterministicPcm(int sampleCount, int seed)
    {
        byte[] data = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = (short)(((i * 37 + seed * 131) % 20_000) - 10_000);
            data[i * 2] = (byte)(sample & 0xFF);
            data[(i * 2) + 1] = (byte)((sample >> 8) & 0xFF);
        }

        return data;
    }
}
