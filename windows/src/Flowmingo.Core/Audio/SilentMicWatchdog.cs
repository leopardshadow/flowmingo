using System.Buffers.Binary;

namespace Flowmingo.Core.Audio;

public sealed record AudioMeterSnapshot(
    float RmsDbfs,
    float NormalizedLevel,
    bool SilentInputWarning,
    double ContinuousSilenceSeconds);

/// <summary>
/// Monitors real-time microphone RMS levels and raises a warning after continuous silence.
/// </summary>
public sealed class SilentMicWatchdog
{
    public const float FloorDbfs = -160.0f;
    public const float DefaultSilenceThresholdDbfs = -55.0f;
    public const double DefaultWarningDurationSeconds = 3.0;

    private double? _silenceStartTimestamp;

    public SilentMicWatchdog(
        float silenceThresholdDbfs = DefaultSilenceThresholdDbfs,
        double warningDurationSeconds = DefaultWarningDurationSeconds)
    {
        SilenceThresholdDbfs = silenceThresholdDbfs;
        WarningDurationSeconds = warningDurationSeconds;
    }

    public float SilenceThresholdDbfs { get; }
    public double WarningDurationSeconds { get; }
    public bool SilentInputWarning { get; private set; }
    public double ContinuousSilenceSeconds { get; private set; }

    public static float ComputeRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return FloorDbfs;
        }

        double sumOfSquares = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double value = samples[i];
            sumOfSquares += value * value;
        }

        double rms = Math.Sqrt(sumOfSquares / samples.Length);
        if (rms <= 1e-8)
        {
            return FloorDbfs;
        }

        float dbfs = (float)(20.0 * Math.Log10(rms));
        return Math.Clamp(dbfs, FloorDbfs, 0.0f);
    }

    public static float ComputeRmsDbfsFromPcm16(ReadOnlySpan<byte> pcm16Bytes)
    {
        int sampleCount = pcm16Bytes.Length / 2;
        if (sampleCount <= 0)
        {
            return FloorDbfs;
        }

        double sumOfSquares = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16Bytes.Slice(i * 2, 2));
            double normalized = sample / 32768.0;
            sumOfSquares += normalized * normalized;
        }

        double rms = Math.Sqrt(sumOfSquares / sampleCount);
        if (rms <= 1e-8)
        {
            return FloorDbfs;
        }

        float dbfs = (float)(20.0 * Math.Log10(rms));
        return Math.Clamp(dbfs, FloorDbfs, 0.0f);
    }

    public static float NormalizeLevel(float dbfs, float minDbfs = -60.0f, float maxDbfs = 0.0f)
    {
        if (maxDbfs <= minDbfs)
        {
            return 0.0f;
        }

        float ratio = (dbfs - minDbfs) / (maxDbfs - minDbfs);
        return Math.Clamp(ratio, 0.0f, 1.0f);
    }

    public void Reset()
    {
        SilentInputWarning = false;
        ContinuousSilenceSeconds = 0.0;
        _silenceStartTimestamp = null;
    }

    public AudioMeterSnapshot Ingest(ReadOnlySpan<float> samples, double timestampSeconds)
    {
        float rmsDbfs = ComputeRmsDbfs(samples);
        return IngestDbfs(rmsDbfs, timestampSeconds);
    }

    public AudioMeterSnapshot IngestDbfs(float rmsDbfs, double timestampSeconds)
    {
        if (rmsDbfs < SilenceThresholdDbfs)
        {
            if (_silenceStartTimestamp.HasValue)
            {
                ContinuousSilenceSeconds = Math.Max(0.0, timestampSeconds - _silenceStartTimestamp.Value);
            }
            else
            {
                _silenceStartTimestamp = timestampSeconds;
                ContinuousSilenceSeconds = 0.0;
            }

            if (ContinuousSilenceSeconds >= WarningDurationSeconds)
            {
                SilentInputWarning = true;
            }
        }
        else
        {
            _silenceStartTimestamp = null;
            ContinuousSilenceSeconds = 0.0;
            SilentInputWarning = false;
        }

        return new AudioMeterSnapshot(
            RmsDbfs: rmsDbfs,
            NormalizedLevel: NormalizeLevel(rmsDbfs),
            SilentInputWarning: SilentInputWarning,
            ContinuousSilenceSeconds: ContinuousSilenceSeconds);
    }
}
