using Flowmingo.Core.Audio;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class SilentMicWatchdogTests
{
    [Fact]
    public void ComputeRmsDbfs_ReturnsFloorForEmptyOrZeroSamples()
    {
        Assert.Equal(SilentMicWatchdog.FloorDbfs, SilentMicWatchdog.ComputeRmsDbfs(ReadOnlySpan<float>.Empty));
        Assert.Equal(SilentMicWatchdog.FloorDbfs, SilentMicWatchdog.ComputeRmsDbfs([0f, 0f, 0f, 0f]));
    }

    [Fact]
    public void ComputeRmsDbfs_ComputesExpectedDecibelsForKnownAmplitude()
    {
        float fullScale = SilentMicWatchdog.ComputeRmsDbfs([1.0f, -1.0f, 1.0f, -1.0f]);
        Assert.InRange(fullScale, -0.01f, 0.0f);

        float halfScale = SilentMicWatchdog.ComputeRmsDbfs([0.5f, -0.5f, 0.5f, -0.5f]);
        Assert.InRange(halfScale, -6.1f, -5.9f);
    }

    [Fact]
    public void ComputeRmsDbfsFromPcm16_HandlesSilenceAndSignal()
    {
        byte[] silence = new byte[320];
        Assert.Equal(SilentMicWatchdog.FloorDbfs, SilentMicWatchdog.ComputeRmsDbfsFromPcm16(silence));

        byte[] loud = new byte[8];
        for (int i = 0; i < 4; i++)
        {
            short sample = 16384; // ~0.5 full scale
            loud[i * 2] = (byte)(sample & 0xFF);
            loud[(i * 2) + 1] = (byte)((sample >> 8) & 0xFF);
        }

        float dbfs = SilentMicWatchdog.ComputeRmsDbfsFromPcm16(loud);
        Assert.InRange(dbfs, -6.2f, -5.8f);
    }

    [Fact]
    public void NormalizeLevel_ClampsToZeroOneRange()
    {
        Assert.Equal(0.0f, SilentMicWatchdog.NormalizeLevel(-160.0f));
        Assert.Equal(0.0f, SilentMicWatchdog.NormalizeLevel(-60.0f));
        Assert.InRange(SilentMicWatchdog.NormalizeLevel(-30.0f), 0.49f, 0.51f);
        Assert.Equal(1.0f, SilentMicWatchdog.NormalizeLevel(0.0f));
        Assert.Equal(1.0f, SilentMicWatchdog.NormalizeLevel(5.0f));
    }

    [Fact]
    public void Watchdog_TriggersWarningAfterThreeSecondsContinuousSilence_AndClearsOnVoice()
    {
        var watchdog = new SilentMicWatchdog();

        AudioMeterSnapshot s0 = watchdog.IngestDbfs(-70.0f, timestampSeconds: 10.0);
        Assert.False(s0.SilentInputWarning);
        Assert.Equal(0.0, s0.ContinuousSilenceSeconds, precision: 3);

        AudioMeterSnapshot s1 = watchdog.IngestDbfs(-60.0f, timestampSeconds: 12.9);
        Assert.False(s1.SilentInputWarning);
        Assert.Equal(2.9, s1.ContinuousSilenceSeconds, precision: 3);

        AudioMeterSnapshot s2 = watchdog.IngestDbfs(-56.0f, timestampSeconds: 13.0);
        Assert.True(s2.SilentInputWarning);
        Assert.True(watchdog.SilentInputWarning);
        Assert.Equal(3.0, s2.ContinuousSilenceSeconds, precision: 3);

        // Voice at or above -55 dBFS immediately clears warning.
        AudioMeterSnapshot voice = watchdog.IngestDbfs(-55.0f, timestampSeconds: 13.2);
        Assert.False(voice.SilentInputWarning);
        Assert.False(watchdog.SilentInputWarning);
        Assert.Equal(0.0, voice.ContinuousSilenceSeconds, precision: 3);
    }

    [Fact]
    public void Watchdog_ResetClearsWarningAndDuration()
    {
        var watchdog = new SilentMicWatchdog();
        _ = watchdog.IngestDbfs(-80.0f, 1.0);
        AudioMeterSnapshot warned = watchdog.IngestDbfs(-80.0f, 4.5);
        Assert.True(warned.SilentInputWarning);

        watchdog.Reset();
        Assert.False(watchdog.SilentInputWarning);
        Assert.Equal(0.0, watchdog.ContinuousSilenceSeconds);

        // Fresh silence window starts from 0 again.
        AudioMeterSnapshot afterReset = watchdog.IngestDbfs(-80.0f, 5.0);
        Assert.False(afterReset.SilentInputWarning);
        Assert.Equal(0.0, afterReset.ContinuousSilenceSeconds);
    }
}
