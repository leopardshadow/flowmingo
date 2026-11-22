using System.Buffers.Binary;
using System.Text;

namespace Flowmingo.Core.Audio;

public sealed record WavFileInfo(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    long DataSizeBytes,
    double DurationSeconds);

/// <summary>
/// Crash-safe 16kHz Mono 16-bit PCM WAV header writer, reader, and crash-recovery repair utility.
/// </summary>
public static class WavHeaderHelper
{
    public const int HeaderSizeBytes = 44;
    public const int DefaultSampleRate = 16_000;
    public const int DefaultChannels = 1;
    public const int DefaultBitsPerSample = 16;

    private const short PcmAudioFormat = 1;
    private const int FmtChunkSize = 16;
    private const long RiffHeaderOverhead = 36L;

    public static byte[] BuildHeader(
        int sampleRate = DefaultSampleRate,
        int channels = DefaultChannels,
        int bitsPerSample = DefaultBitsPerSample,
        long dataSizeBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), bitsPerSample, "Bits per sample must be a positive multiple of 8.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(dataSizeBytes);

        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int byteRate = sampleRate * blockAlign;
        long clampedDataSize = Math.Min(dataSizeBytes, int.MaxValue - RiffHeaderOverhead);
        int riffChunkSize = (int)(RiffHeaderOverhead + clampedDataSize);
        int dataChunkSize = (int)clampedDataSize;

        byte[] header = new byte[HeaderSizeBytes];
        Encoding.ASCII.GetBytes("RIFF", header.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), riffChunkSize);
        Encoding.ASCII.GetBytes("WAVE", header.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", header.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16, 4), FmtChunkSize);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20, 2), PcmAudioFormat);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32, 2), blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34, 2), (short)bitsPerSample);
        Encoding.ASCII.GetBytes("data", header.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40, 4), dataChunkSize);
        return header;
    }

    public static void WritePlaceholderHeader(
        Stream stream,
        int sampleRate = DefaultSampleRate,
        int channels = DefaultChannels,
        int bitsPerSample = DefaultBitsPerSample)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = BuildHeader(sampleRate, channels, bitsPerSample, dataSizeBytes: 0);
        stream.Write(header);
        stream.Flush();
    }

    public static WavFileInfo? FinalizeHeader(
        string filePath,
        int defaultSampleRate = DefaultSampleRate,
        int defaultChannels = DefaultChannels,
        int defaultBitsPerSample = DefaultBitsPerSample) =>
        RepairHeaderIfNeeded(filePath, defaultSampleRate, defaultChannels, defaultBitsPerSample);

    /// <summary>
    /// Patches the RIFF chunk size and data chunk size from actual disk length, aligning down to whole
    /// sample frames if a crash truncated a partial sample. Returns null if the file is missing,
    /// invalid, or has zero PCM payload bytes.
    /// </summary>
    public static WavFileInfo? RepairHeaderIfNeeded(
        string filePath,
        int defaultSampleRate = DefaultSampleRate,
        int defaultChannels = DefaultChannels,
        int defaultBitsPerSample = DefaultBitsPerSample)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long fileLength = stream.Length;
        if (fileLength <= HeaderSizeBytes)
        {
            return null;
        }

        byte[] headerBytes = new byte[HeaderSizeBytes];
        int bytesRead = stream.Read(headerBytes, 0, HeaderSizeBytes);
        if (bytesRead < HeaderSizeBytes || !IsRiffWaveHeader(headerBytes))
        {
            return null;
        }

        if (Encoding.ASCII.GetString(headerBytes, 12, 4) != "fmt "
            || Encoding.ASCII.GetString(headerBytes, 36, 4) != "data")
        {
            return null;
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(16, 4)) != FmtChunkSize)
        {
            return null;
        }

        if (BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(20, 2)) != PcmAudioFormat)
        {
            return null;
        }

        int parsedChannels = BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(22, 2));
        int parsedSampleRate = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(24, 4));
        int parsedBitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(34, 2));

        int channels = parsedChannels > 0 ? parsedChannels : defaultChannels;
        int sampleRate = parsedSampleRate > 0 ? parsedSampleRate : defaultSampleRate;
        int bitsPerSample = (parsedBitsPerSample > 0 && parsedBitsPerSample % 8 == 0)
            ? parsedBitsPerSample
            : defaultBitsPerSample;

        int blockAlign = channels * (bitsPerSample / 8);
        long byteRate = (long)sampleRate * blockAlign;
        if (blockAlign <= 0 || byteRate <= 0)
        {
            return null;
        }

        long rawPayloadBytes = fileLength - HeaderSizeBytes;
        long alignedDataBytes = (rawPayloadBytes / blockAlign) * blockAlign;
        if (alignedDataBytes <= 0)
        {
            return null;
        }

        long clampedDataBytes = Math.Min(alignedDataBytes, int.MaxValue - RiffHeaderOverhead);
        int existingRiffSize = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(4, 4));
        int existingDataSize = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(40, 4));
        int expectedRiffSize = (int)(RiffHeaderOverhead + clampedDataBytes);
        int expectedDataSize = (int)clampedDataBytes;

        bool needsRewrite = existingRiffSize != expectedRiffSize
            || existingDataSize != expectedDataSize
            || HeaderSizeBytes + clampedDataBytes != fileLength;

        if (needsRewrite)
        {
            byte[] repairedHeader = BuildHeader(sampleRate, channels, bitsPerSample, clampedDataBytes);
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(repairedHeader, 0, repairedHeader.Length);
            if (HeaderSizeBytes + clampedDataBytes != fileLength)
            {
                stream.SetLength(HeaderSizeBytes + clampedDataBytes);
            }

            stream.Flush(flushToDisk: true);
        }

        double durationSeconds = (double)clampedDataBytes / byteRate;
        return new WavFileInfo(
            SampleRate: sampleRate,
            Channels: channels,
            BitsPerSample: bitsPerSample,
            DataSizeBytes: clampedDataBytes,
            DurationSeconds: durationSeconds);
    }

    public static WavFileInfo? ReadWavInfo(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length < HeaderSizeBytes)
        {
            return null;
        }

        byte[] headerBytes = new byte[HeaderSizeBytes];
        if (stream.Read(headerBytes, 0, HeaderSizeBytes) < HeaderSizeBytes || !IsRiffWaveHeader(headerBytes))
        {
            return null;
        }

        if (Encoding.ASCII.GetString(headerBytes, 12, 4) != "fmt "
            || Encoding.ASCII.GetString(headerBytes, 36, 4) != "data")
        {
            return null;
        }

        if (BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(20, 2)) != PcmAudioFormat)
        {
            return null;
        }

        int channels = BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(22, 2));
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(headerBytes.AsSpan(24, 4));
        int bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(headerBytes.AsSpan(34, 2));
        uint dataSizeUnsigned = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(40, 4));

        if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0 || bitsPerSample % 8 != 0)
        {
            return null;
        }

        long byteRate = (long)sampleRate * channels * (bitsPerSample / 8);
        if (byteRate <= 0)
        {
            return null;
        }

        return new WavFileInfo(
            SampleRate: sampleRate,
            Channels: channels,
            BitsPerSample: bitsPerSample,
            DataSizeBytes: dataSizeUnsigned,
            DurationSeconds: (double)dataSizeUnsigned / byteRate);
    }

    public static bool HasRiffWaveHeader(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length < 12)
        {
            return false;
        }

        byte[] prefix = new byte[12];
        return stream.Read(prefix, 0, 12) == 12 && IsRiffWaveHeader(prefix);
    }

    public static WavFileInfo SynthesizeSpeechLikeWav(
        string filePath,
        double durationSeconds = 1.5,
        int sampleRate = DefaultSampleRate,
        int channels = DefaultChannels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        string? parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        int totalFrames = Math.Max(1, (int)Math.Round(durationSeconds * sampleRate));
        byte[] pcmBytes = new byte[totalFrames * channels * 2];
        Span<byte> pcmSpan = pcmBytes;

        // Deterministic multi-harmonic speech-like envelope (fundamental + formants).
        for (int frame = 0; frame < totalFrames; frame++)
        {
            double t = (double)frame / sampleRate;
            double envelope = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * (t % 0.35) / 0.35));
            double signal = (0.55 * Math.Sin(2.0 * Math.PI * 190.0 * t))
                + (0.30 * Math.Sin(2.0 * Math.PI * 520.0 * t))
                + (0.15 * Math.Sin(2.0 * Math.PI * 1180.0 * t));
            short sample = (short)Math.Clamp(Math.Round(signal * envelope * 0.45 * short.MaxValue), short.MinValue, short.MaxValue);

            for (int ch = 0; ch < channels; ch++)
            {
                int offset = ((frame * channels) + ch) * 2;
                BinaryPrimitives.WriteInt16LittleEndian(pcmSpan.Slice(offset, 2), sample);
            }
        }

        using (FileStream fs = File.Create(filePath))
        {
            WritePlaceholderHeader(fs, sampleRate, channels, DefaultBitsPerSample);
            fs.Write(pcmBytes);
            fs.Flush(flushToDisk: true);
        }

        return FinalizeHeader(filePath, sampleRate, channels, DefaultBitsPerSample)
            ?? throw new InvalidOperationException($"Failed to finalize synthesized WAV file: {filePath}");
    }

    private static bool IsRiffWaveHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12)
        {
            return false;
        }

        return bytes[0] == 'R'
            && bytes[1] == 'I'
            && bytes[2] == 'F'
            && bytes[3] == 'F'
            && bytes[8] == 'W'
            && bytes[9] == 'A'
            && bytes[10] == 'V'
            && bytes[11] == 'E';
    }
}
