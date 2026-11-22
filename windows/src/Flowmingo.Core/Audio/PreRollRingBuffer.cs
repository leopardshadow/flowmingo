namespace Flowmingo.Core.Audio;

/// <summary>
/// Thread-safe circular PCM ring buffer used to capture pre-roll audio before a key tap completes.
/// </summary>
public sealed class PreRollRingBuffer
{
    private readonly object _gate = new();
    private readonly byte[] _buffer;
    private int _writeIndex;
    private int _count;

    public PreRollRingBuffer(int capacityBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        CapacityBytes = capacityBytes;
        _buffer = new byte[capacityBytes];
    }

    public int CapacityBytes { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public static PreRollRingBuffer ForDuration(
        int durationMilliseconds,
        int sampleRate = WavHeaderHelper.DefaultSampleRate,
        int channels = WavHeaderHelper.DefaultChannels,
        int bitsPerSample = WavHeaderHelper.DefaultBitsPerSample)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), bitsPerSample, "Bits per sample must be a positive multiple of 8.");
        }

        int blockAlign = channels * (bitsPerSample / 8);
        long totalBytes = ((long)sampleRate * blockAlign * durationMilliseconds) / 1000L;
        long alignedBytes = Math.Max(blockAlign, (totalBytes / blockAlign) * blockAlign);
        return new PreRollRingBuffer((int)Math.Min(int.MaxValue, alignedBytes));
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            if (data.Length >= CapacityBytes)
            {
                data.Slice(data.Length - CapacityBytes, CapacityBytes).CopyTo(_buffer);
                _writeIndex = 0;
                _count = CapacityBytes;
                return;
            }

            int firstPart = Math.Min(data.Length, CapacityBytes - _writeIndex);
            data.Slice(0, firstPart).CopyTo(_buffer.AsSpan(_writeIndex, firstPart));

            int remaining = data.Length - firstPart;
            if (remaining > 0)
            {
                data.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0, remaining));
            }

            _writeIndex = (_writeIndex + data.Length) % CapacityBytes;
            _count = Math.Min(CapacityBytes, _count + data.Length);
        }
    }

    public byte[] Snapshot()
    {
        lock (_gate)
        {
            return CopyChronologicalLocked();
        }
    }

    public byte[] DrainAndClear()
    {
        lock (_gate)
        {
            byte[] result = CopyChronologicalLocked();
            _writeIndex = 0;
            _count = 0;
            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _writeIndex = 0;
            _count = 0;
            Array.Clear(_buffer);
        }
    }

    private byte[] CopyChronologicalLocked()
    {
        if (_count == 0)
        {
            return Array.Empty<byte>();
        }

        byte[] output = new byte[_count];
        int readStart = (_writeIndex - _count + CapacityBytes) % CapacityBytes;
        int firstPart = Math.Min(_count, CapacityBytes - readStart);
        Buffer.BlockCopy(_buffer, readStart, output, 0, firstPart);

        int remaining = _count - firstPart;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_buffer, 0, output, firstPart, remaining);
        }

        return output;
    }
}
