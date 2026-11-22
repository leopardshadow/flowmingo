using System.Diagnostics.CodeAnalysis;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Storage;

namespace Flowmingo.WinKit.Audio;

public sealed record AudioInputDevice(string Id, string Name, bool IsDefault = false);

public sealed class AudioMeterEventArgs : EventArgs
{
    public AudioMeterEventArgs(float rmsDbfs, float normalizedLevel, double timestampSeconds)
    {
        RmsDbfs = rmsDbfs;
        NormalizedLevel = normalizedLevel;
        TimestampSeconds = timestampSeconds;
    }

    public float RmsDbfs { get; }
    public float NormalizedLevel { get; }
    public double TimestampSeconds { get; }
}

public interface IWinAudioCaptureEngine : IAudioCaptureEngine
{
    event EventHandler<AudioMeterEventArgs>? MeterUpdated;

    string? SelectedMicrophoneId { get; }

    IReadOnlyList<AudioInputDevice> GetAvailableMicrophones();

    void SelectMicrophone(string? deviceId);

    Task<string> SwitchActiveMicrophoneAsync(string? deviceId, CancellationToken cancellationToken = default);
}

public interface IAudioPlaybackService : IDisposable
{
    event EventHandler? PlaybackStateChanged;

    Guid? PlayingRecordId { get; }
    bool IsPlaying { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }

    void TogglePlay(Guid recordId, string filePath);
    void StopPlayback();
    void Seek(TimeSpan position);
}

/// <summary>
/// Crash-safe streaming WAV writer that writes a 44-byte placeholder RIFF header up front,
/// streams PCM chunks to disk with periodic flush-to-disk barriers, and finalizes the header on close.
/// Disposing without calling <see cref="FinalizeFile"/> leaves all flushed PCM bytes intact on disk
/// for <see cref="WavHeaderHelper.RepairHeaderIfNeeded"/> crash recovery.
/// </summary>
public sealed class StreamingWavFileWriter : IDisposable
{
    private readonly object _gate = new();
    private readonly long _byteRate;
    private FileStream? _stream;
    private long _totalPcmBytesWritten;
    private int _bytesSinceLastFlush;
    private int _diskFlushCount;
    private bool _isFinalized;
    private bool _disposed;

    public StreamingWavFileWriter(
        string filePath,
        int sampleRate = WavHeaderHelper.DefaultSampleRate,
        int channels = WavHeaderHelper.DefaultChannels,
        int bitsPerSample = WavHeaderHelper.DefaultBitsPerSample,
        int flushThresholdBytes = 16_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitsPerSample),
                bitsPerSample,
                "Bits per sample must be a positive multiple of 8.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flushThresholdBytes);

        FilePath = filePath;
        SampleRate = sampleRate;
        Channels = channels;
        BitsPerSample = bitsPerSample;
        FlushThresholdBytes = flushThresholdBytes;
        _byteRate = (long)sampleRate * channels * (bitsPerSample / 8);

        string? parentDir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        _stream = new FileStream(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 8192,
            FileOptions.SequentialScan);

        WavHeaderHelper.WritePlaceholderHeader(_stream, sampleRate, channels, bitsPerSample);
        _stream.Flush(flushToDisk: true);
    }

    public string FilePath { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public int BitsPerSample { get; }
    public int FlushThresholdBytes { get; }

    public long TotalPcmBytesWritten
    {
        get
        {
            lock (_gate)
            {
                return _totalPcmBytesWritten;
            }
        }
    }

    public double DurationSeconds
    {
        get
        {
            lock (_gate)
            {
                return _byteRate > 0 ? (double)_totalPcmBytesWritten / _byteRate : 0.0;
            }
        }
    }

    public int DiskFlushCount
    {
        get
        {
            lock (_gate)
            {
                return _diskFlushCount;
            }
        }
    }

    public bool IsFinalized
    {
        get
        {
            lock (_gate)
            {
                return _isFinalized;
            }
        }
    }

    public void WritePreRoll(PreRollRingBuffer preRoll)
    {
        ArgumentNullException.ThrowIfNull(preRoll);
        byte[] buffered = preRoll.DrainAndClear();
        if (buffered.Length > 0)
        {
            WritePcm(buffered);
        }
    }

    public void WritePcm(ReadOnlySpan<byte> pcmBytes)
    {
        if (pcmBytes.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isFinalized || _stream is null)
            {
                throw new InvalidOperationException("Cannot write PCM data after WAV file has been finalized.");
            }

            _stream.Write(pcmBytes);
            _totalPcmBytesWritten += pcmBytes.Length;
            _bytesSinceLastFlush += pcmBytes.Length;

            if (_bytesSinceLastFlush >= FlushThresholdBytes)
            {
                _stream.Flush(flushToDisk: true);
                _bytesSinceLastFlush = 0;
                _diskFlushCount++;
            }
        }
    }

    public void FlushToDisk()
    {
        lock (_gate)
        {
            if (_disposed || _stream is null)
            {
                return;
            }

            _stream.Flush(flushToDisk: true);
            _bytesSinceLastFlush = 0;
            _diskFlushCount++;
        }
    }

    public WavFileInfo FinalizeFile()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stream is not null)
            {
                _stream.Flush(flushToDisk: true);
                _stream.Dispose();
                _stream = null;
                _bytesSinceLastFlush = 0;
                _diskFlushCount++;
            }

            _isFinalized = true;
        }

        WavFileInfo? info = WavHeaderHelper.FinalizeHeader(FilePath, SampleRate, Channels, BitsPerSample);
        if (info is not null)
        {
            return info;
        }

        return new WavFileInfo(SampleRate, Channels, BitsPerSample, 0, 0.0);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }
}

public sealed record AudioCompressionSwapResult(
    bool Succeeded,
    bool UsedFallbackWav,
    RecordingRecord Record,
    string? ErrorMessage = null);

/// <summary>
/// Wraps a pluggable audio encoder (Media Foundation AAC on Windows) with Zero-Audio-Loss invariants:
/// writes to a temporary file, verifies size &gt; 0, promotes atomically, updates DB first, and deletes WAV last.
/// Any failure cleans up temp files and preserves the original WAV untouched.
/// </summary>
public sealed class SafeAudioCompressor : IAudioCompressor
{
    private readonly Func<string, string, CancellationToken, Task> _encodeToM4a;

    public SafeAudioCompressor(Func<string, string, CancellationToken, Task> encodeToM4a)
    {
        _encodeToM4a = encodeToM4a ?? throw new ArgumentNullException(nameof(encodeToM4a));
    }

    public async Task CompressToM4aAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        if (!File.Exists(sourcePath) || new FileInfo(sourcePath).Length <= 0)
        {
            throw new FileNotFoundException("Source audio file is missing or empty.", sourcePath);
        }

        TryDeleteFile(destinationPath);

        try
        {
            await _encodeToM4a(sourcePath, destinationPath, cancellationToken);
            var info = new FileInfo(destinationPath);
            if (!info.Exists || info.Length <= 0)
            {
                TryDeleteFile(destinationPath);
                throw new InvalidOperationException("Compressed M4A file is missing or 0 bytes.");
            }
        }
        catch
        {
            TryDeleteFile(destinationPath);
            throw;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Zero Audio Loss boundary: any compression or swap error falls back safely to original WAV.")]
    public async Task<AudioCompressionSwapResult> CompressAndSwapAsync(
        IRecordingVault vault,
        Guid recordingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vault);

        RecordingRecord record = await vault.GetRecordingAsync(recordingId, cancellationToken)
            ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {recordingId} not found.");

        if (string.IsNullOrWhiteSpace(record.AudioRelativePath))
        {
            return new AudioCompressionSwapResult(false, true, record, "Recording has no audio file path.");
        }

        string sourcePath = vault.GetAudioFilePath(record.AudioRelativePath);
        string tempRelativePath = $"{recordingId:D}.tmp.m4a";
        string tempPath = vault.GetAudioFilePath(tempRelativePath);
        string finalRelativePath = $"{recordingId:D}.m4a";
        string finalPath = vault.GetAudioFilePath(finalRelativePath);

        try
        {
            await CompressToM4aAsync(sourcePath, tempPath, cancellationToken);
            File.Move(tempPath, finalPath, overwrite: true);
            RecordingRecord swapped = await vault.SwapAudioFileAsync(
                recordingId,
                finalRelativePath,
                AudioFormat.M4a,
                cancellationToken);
            return new AudioCompressionSwapResult(true, false, swapped);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            return new AudioCompressionSwapResult(false, true, record, ex.Message);
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp file.
        }
    }
}
