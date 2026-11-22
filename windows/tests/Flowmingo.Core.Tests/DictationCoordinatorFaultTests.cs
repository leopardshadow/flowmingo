using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Retry;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class DictationCoordinatorFaultTests
{
    [Fact]
    public async Task NetworkOfflineAndConnectivityRecovery_SchedulesRetryAndWakesWithoutAutoPaste()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine();
        var focus = new FakeFocusDetector { CurrentFocus = new FocusContext(true, "notepad.exe:1") };
        var inserter = new FakeTextInserter();
        var clock = new FakeClock();
        bool failWithOffline = true;
        var provider = new FakeTranscriptionProvider
        {
            Handler = _ =>
            {
                if (failWithOffline)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.NetworkOffline, "Offline");
                }

                return Task.FromResult(new TranscriptionResult("raw", "補送完成的文字。", ["zh-TW"], "gemini-flash", 120));
            },
        };

        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, focus, inserter, new FakeApiKeyProvider(), clock: clock);
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.HandleConnectivityChangeAsync(NetworkConnectivity.Offline);
        _ = await coordinator.StartRecordingAsync();
        RecordingRecord failed = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.RetryingScheduled, failed.Status);
        Assert.Equal(TranscriptionErrorKind.NetworkOffline, failed.ErrorKind);
        Assert.Equal(1, failed.RetryCount);
        Assert.Equal(clock.UtcNow.AddSeconds(2), failed.NextRetryAt);
        Assert.True(File.Exists(vault.GetAudioFilePath(failed.AudioRelativePath!)));

        // Network returns online -> immediately wakes retryingScheduled item and emits BackgroundRetryCompleted (NEVER Paste!).
        failWithOffline = false;
        IReadOnlyList<RecordingRecord> recovered = await coordinator.HandleConnectivityChangeAsync(NetworkConnectivity.Online);

        RecordingRecord completed = Assert.Single(recovered);
        Assert.Equal(RecordingStatus.Completed, completed.Status);
        Assert.Equal("補送完成的文字。", completed.PolishedText);
        Assert.Empty(inserter.InsertedTexts);
        Assert.Contains(
            coordinator.DeliveryEvents,
            e => e.Kind == DeliveryEventKind.BackgroundRetryCompleted && e.Record?.Id == completed.Id);
    }

    [Theory]
    [InlineData(TranscriptionErrorKind.AuthInvalid)]
    [InlineData(TranscriptionErrorKind.QuotaExceeded)]
    public async Task ActionRequiredErrors_StopAutoRetryAndPreserveAudio(TranscriptionErrorKind errorKind)
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var provider = new FakeTranscriptionProvider
        {
            Handler = _ => throw new TranscriptionException(errorKind, "Action needed"),
        };
        var clock = new FakeClock();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, new FakeAudioCaptureEngine(), new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider(), clock: clock);
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord result = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.FailedActionRequired, result.Status);
        Assert.Equal(errorKind, result.ErrorKind);
        Assert.Null(result.NextRetryAt);
        Assert.Equal(0, result.RetryCount);
        Assert.True(File.Exists(vault.GetAudioFilePath(result.AudioRelativePath!)));

        // Due retries and network recovery must NOT poll failedActionRequired items.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(await coordinator.ProcessDueRetriesAsync());
    }

    [Fact]
    public async Task ZeroByteRecordedFile_FailsActionRequiredAudioCorrupted_NeverCallsProvider()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { WriteZeroByteFileOnStop = true };
        var provider = new FakeTranscriptionProvider();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord result = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.FailedActionRequired, result.Status);
        Assert.Equal(TranscriptionErrorKind.AudioCorrupted, result.ErrorKind);
        Assert.Empty(provider.ReceivedRequests);
    }

    [Fact]
    public async Task CompressionFailure_FallsBackToOriginalWavAndStillCompletes()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var compressor = new FakeAudioCompressor { ShouldFail = true };
        var provider = new FakeTranscriptionProvider();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, new FakeAudioCaptureEngine(), new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider(), compressor);
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord completed = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.Completed, completed.Status);
        Assert.Equal(AudioFormat.Wav, completed.AudioFormat);
        Assert.True(File.Exists(vault.GetAudioFilePath(completed.AudioRelativePath!)));
        Assert.Single(provider.ReceivedRequests);
        Assert.Equal(AudioFormat.Wav, provider.ReceivedRequests[0].AudioFormat);
    }

    [Fact]
    public async Task TextInserterUipiFailure_FallsBackToCopyPopupWithoutLosingTranscript()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var inserter = new FakeTextInserter
        {
            NextException = new UnauthorizedAccessException("UIPI blocked elevated target window"),
        };
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), new FakeAudioCaptureEngine(), new FakeFocusDetector(), inserter, new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord completed = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.Completed, completed.Status);
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.ShowCopyPopup && e.Record?.Id == completed.Id);
    }
}
