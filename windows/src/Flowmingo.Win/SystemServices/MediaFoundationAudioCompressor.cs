using System.Diagnostics.CodeAnalysis;
using Flowmingo.Core.Coordinator;
using Flowmingo.WinKit.Audio;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Compresses PCM WAV files to lightweight AAC (.m4a) using Windows built-in Media Foundation
/// wrapped inside <see cref="SafeAudioCompressor"/> (zero external ffmpeg dependency).
/// Resamples 16 kHz voice recordings to 44.1 kHz 16-bit PCM as required by Windows' AAC MFT encoder.
/// </summary>
public sealed class MediaFoundationAudioCompressor : IAudioCompressor
{
    private const int AacTargetSampleRate = 44_100;
    private const int DefaultAacBitRate = 96_000;
    private static readonly object InitGate = new();
    private static bool s_mediaFoundationStarted;

    private readonly SafeAudioCompressor _safeCompressor;

    public MediaFoundationAudioCompressor(int bitRate = DefaultAacBitRate)
    {
        _safeCompressor = new SafeAudioCompressor((sourcePath, destinationPath, cancellationToken) =>
            EncodeWithMediaFoundationAsync(sourcePath, destinationPath, bitRate, cancellationToken));
    }

    public Task CompressToM4aAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default) =>
        _safeCompressor.CompressToM4aAsync(sourcePath, destinationPath, cancellationToken);

    private static Task EncodeWithMediaFoundationAsync(
        string sourcePath,
        string destinationPath,
        int requestedBitRate,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureMediaFoundationInitialized();

            using WaveStream reader = OpenSourceReader(sourcePath);
            ISampleProvider sampleProvider = reader.ToSampleProvider();

            if (sampleProvider.WaveFormat.Channels == 2)
            {
                sampleProvider = new StereoToMonoSampleProvider(sampleProvider)
                {
                    LeftVolume = 0.5f,
                    RightVolume = 0.5f,
                };
            }

            // Windows' built-in CLSID_AACMFTEncoder strictly requires 44,100 Hz or 48,000 Hz 16-bit PCM.
            int targetSampleRate = sampleProvider.WaveFormat.SampleRate is 44_100 or 48_000
                ? sampleProvider.WaveFormat.SampleRate
                : AacTargetSampleRate;

            if (sampleProvider.WaveFormat.SampleRate != targetSampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, targetSampleRate);
            }

            var pcm16Provider = new SampleToWaveProvider16(sampleProvider);
            int bitRate = ResolveSupportedBitRate(pcm16Provider.WaveFormat, requestedBitRate);
            MediaFoundationEncoder.EncodeToAac(pcm16Provider, destinationPath, bitRate);
        }, cancellationToken);
    }

    private static WaveStream OpenSourceReader(string sourcePath) =>
        sourcePath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(sourcePath)
            : new AudioFileReader(sourcePath);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Bitrate probe falls back safely to requested/default 96kbps bitrate if MFT query is unavailable.")]
    private static int ResolveSupportedBitRate(WaveFormat pcmFormat, int requestedBitRate)
    {
        try
        {
            int[] supported = MediaFoundationEncoder.GetEncodeBitrates(
                AudioSubtypes.MFAudioFormat_AAC,
                pcmFormat.SampleRate,
                pcmFormat.Channels);
            if (supported.Length > 0)
            {
                return supported.OrderBy(b => Math.Abs(b - requestedBitRate)).First();
            }
        }
        catch (Exception)
        {
            // Fall back to default Windows AAC bitrate.
        }

        return Math.Max(requestedBitRate, DefaultAacBitRate);
    }

    private static void EnsureMediaFoundationInitialized()
    {
        lock (InitGate)
        {
            if (!s_mediaFoundationStarted)
            {
                MediaFoundationApi.Startup();
                s_mediaFoundationStarted = true;
            }
        }
    }
}
