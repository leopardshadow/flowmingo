using System.Buffers.Binary;
using System.Text;
using Flowmingo.Core.Audio;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class WavHeaderHelperAndPreRollTests
{
    [Fact]
    public void BuildHeader_ProducesValid44Byte16kHzMono16BitPcmRiffHeader()
    {
        const long dataSize = 32_000; // 1.0s at 16kHz mono 16-bit
        byte[] header = WavHeaderHelper.BuildHeader(dataSizeBytes: dataSize);

        Assert.Equal(44, header.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal(36 + (int)dataSize, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(header, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(header, 12, 4));
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16, 4)));
        Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(20, 2)));
        Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(22, 2)));
        Assert.Equal(16_000, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24, 4)));
        Assert.Equal(32_000, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28, 4)));
        Assert.Equal((short)2, BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(32, 2)));
        Assert.Equal((short)16, BinaryPrimitives.ReadInt16LittleEndian(header.AsSpan(34, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(header, 36, 4));
        Assert.Equal((int)dataSize, BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(40, 4)));
    }

    [Fact]
    public void FinalizeHeader_UpdatesExactRiffAndDataChunkSizes()
    {
        using var temp = new TempVaultDirectory();
        string wavPath = Path.Combine(temp.RootPath, "finalized.wav");

        byte[] pcm = new byte[16_000]; // 0.5s
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (byte)(i % 251);
        }

        using (FileStream fs = File.Create(wavPath))
        {
            WavHeaderHelper.WritePlaceholderHeader(fs);
            fs.Write(pcm);
        }

        WavFileInfo? info = WavHeaderHelper.FinalizeHeader(wavPath);
        Assert.NotNull(info);
        Assert.Equal(16_000, info.SampleRate);
        Assert.Equal(1, info.Channels);
        Assert.Equal(16, info.BitsPerSample);
        Assert.Equal(16_000, info.DataSizeBytes);
        Assert.Equal(0.5, info.DurationSeconds, precision: 3);

        WavFileInfo? readBack = WavHeaderHelper.ReadWavInfo(wavPath);
        Assert.Equal(info, readBack);
    }

    [Fact]
    public void RepairHeaderIfNeeded_RepairsUnfinalizedCrashTruncatedWavAndAlignsOddTailByte()
    {
        using var temp = new TempVaultDirectory();
        string wavPath = Path.Combine(temp.RootPath, "crashed.wav");

        // Write 44-byte placeholder header (0x00000000 data size) + 3201 bytes (odd trailing byte).
        byte[] pcmWithOddTail = new byte[3201];
        for (int i = 0; i < pcmWithOddTail.Length; i++)
        {
            pcmWithOddTail[i] = (byte)((i * 7) & 0xFF);
        }

        using (FileStream fs = File.Create(wavPath))
        {
            WavHeaderHelper.WritePlaceholderHeader(fs);
            fs.Write(pcmWithOddTail);
        }

        WavFileInfo? repaired = WavHeaderHelper.RepairHeaderIfNeeded(wavPath);
        Assert.NotNull(repaired);
        Assert.Equal(3200, repaired.DataSizeBytes);
        Assert.Equal(0.1, repaired.DurationSeconds, precision: 4);

        byte[] repairedBytes = File.ReadAllBytes(wavPath);
        Assert.Equal(44 + 3200, repairedBytes.Length);
        Assert.Equal(36 + 3200, BinaryPrimitives.ReadInt32LittleEndian(repairedBytes.AsSpan(4, 4)));
        Assert.Equal(3200, BinaryPrimitives.ReadInt32LittleEndian(repairedBytes.AsSpan(40, 4)));
        Assert.Equal(pcmWithOddTail.AsSpan(0, 3200).ToArray(), repairedBytes.AsSpan(44, 3200).ToArray());
    }

    [Fact]
    public void RepairHeaderIfNeeded_ReturnsNullForHeaderOnlyOrCorruptFile()
    {
        using var temp = new TempVaultDirectory();
        string headerOnlyPath = Path.Combine(temp.RootPath, "header-only.wav");
        File.WriteAllBytes(headerOnlyPath, WavHeaderHelper.BuildHeader(dataSizeBytes: 0));
        Assert.Null(WavHeaderHelper.RepairHeaderIfNeeded(headerOnlyPath));

        string garbagePath = Path.Combine(temp.RootPath, "garbage.wav");
        File.WriteAllBytes(garbagePath, new byte[128]);
        Assert.Null(WavHeaderHelper.RepairHeaderIfNeeded(garbagePath));
    }

    [Fact]
    public void PreRollRingBuffer_PreservesLastNMillisecondsInChronologicalOrderAcrossWrapAround()
    {
        // 350ms at 16kHz mono 16-bit = 11,200 bytes.
        var durationBuffer = PreRollRingBuffer.ForDuration(350);
        Assert.Equal(11_200, durationBuffer.CapacityBytes);

        // Small ring buffer for exact wrap-around verification.
        var ring = new PreRollRingBuffer(capacityBytes: 8);
        ring.Write([1, 2, 3, 4, 5]);
        Assert.Equal(5, ring.Count);
        Assert.Equal([1, 2, 3, 4, 5], ring.Snapshot());

        // Write 6 more bytes -> wraps around, keeping last 8 bytes: [4, 5, 6, 7, 8, 9, 10, 11].
        ring.Write([6, 7, 8, 9, 10, 11]);
        Assert.Equal(8, ring.Count);
        Assert.Equal([4, 5, 6, 7, 8, 9, 10, 11], ring.Snapshot());

        // Write larger than capacity -> keeps last 8 bytes of the write.
        ring.Write([20, 21, 22, 23, 24, 25, 26, 27, 28, 29]);
        Assert.Equal(8, ring.Count);

        byte[] drained = ring.DrainAndClear();
        Assert.Equal([22, 23, 24, 25, 26, 27, 28, 29], drained);
        Assert.Equal(0, ring.Count);
        Assert.Empty(ring.Snapshot());
    }
}
