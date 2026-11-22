using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Retry;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class DictationCoordinatorRegressionTests
{
    [Fact]
    public async Task BackgroundRetryCompletion_NeverClobbersActiveRecordingHud_AndNeverAutoPastes()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { MicDeviceName = "Active Live Mic" };
        var focus = new FakeFocusDetector { CurrentFocus = new FocusContext(true, "notepad.exe:1") };
        var inserter = new FakeTextInserter();
        var clock = new FakeClock();
        int callCount = 0;
        var provider = new FakeTranscriptionProvider
        {
            Handler = _ =>
            {
                callCount++;
                if (callCount == 1)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.ServerError, "503 temporary");
                }

                return Task.FromResult(new TranscriptionResult("raw", "背景補送文字。", ["zh-TW"], "gemini-flash", 95));
            },
        };

        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, focus, inserter, new FakeApiKeyProvider(), clock: clock);

        List<HudState> hudTransitions = [];
        using var coordinator = new DictationCoordinator(
            deps,
            onHudStateChanged: state =>
            {
                hudTransitions.Add(state);
                return Task.CompletedTask;
            });

        // 1. First dictation fails with 503 -> scheduled for retry in 2s.
        _ = await coordinator.StartRecordingAsync();
        RecordingRecord retrying = await coordinator.StopRecordingAndTranscribeAsync();
        Assert.Equal(RecordingStatus.RetryingScheduled, retrying.Status);

        // 2. User starts a NEW recording while the first one is pending retry.
        RecordingRecord activeRecording = await coordinator.StartRecordingAsync();
        Assert.Equal(HudStateKind.Recording, coordinator.HudState.Kind);
        Assert.Equal(activeRecording.Id, coordinator.HudState.RecordId);
        int hudCountBeforeRetry = hudTransitions.Count;

        // 3. Backoff elapses and background retry completes WHILE second recording is still active!
        clock.Advance(TimeSpan.FromSeconds(5));
        IReadOnlyList<RecordingRecord> retried = await coordinator.ProcessDueRetriesAsync();

        RecordingRecord completedRetry = Assert.Single(retried);
        Assert.Equal(retrying.Id, completedRetry.Id);
        Assert.Equal(RecordingStatus.Completed, completedRetry.Status);

        // HUD MUST remain on the active recording and not have been clobbered!
        Assert.Equal(HudStateKind.Recording, coordinator.HudState.Kind);
        Assert.Equal(activeRecording.Id, coordinator.HudState.RecordId);
        Assert.Equal(hudCountBeforeRetry, hudTransitions.Count);

        // Background retry MUST emit BackgroundRetryCompleted and NEVER auto-paste.
        Assert.Empty(inserter.InsertedTexts);
        Assert.Contains(
            coordinator.DeliveryEvents,
            e => e.Kind == DeliveryEventKind.BackgroundRetryCompleted && e.Record?.Id == retrying.Id);
    }

    [Fact]
    public async Task MissingApiKey_MarksActionRequiredWithoutThrowingOrDeletingAudio()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var apiKeyProvider = new FakeApiKeyProvider { ApiKey = "   " };
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), new FakeAudioCaptureEngine(), new FakeFocusDetector(), new FakeTextInserter(), apiKeyProvider);
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord result = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.FailedActionRequired, result.Status);
        Assert.Equal(TranscriptionErrorKind.AuthInvalid, result.ErrorKind);
        Assert.True(File.Exists(vault.GetAudioFilePath(result.AudioRelativePath!)));

        // After user enters valid API key and clicks Retry, transcription succeeds!
        apiKeyProvider.ApiKey = "valid-key";
        RecordingRecord retried = await coordinator.RetryRecordingAsync(result.Id);
        Assert.Equal(RecordingStatus.Completed, retried.Status);
        Assert.Equal("明天下午 4 點開會。", retried.PolishedText);
    }

    [Fact]
    public async Task StartRecordingFailure_CleansUpWriteAheadRowAndReturnsHudToIdle()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine
        {
            StartRecordingException = new InvalidOperationException("No microphone available"),
        };
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.StartRecordingAsync());
        Assert.Null(coordinator.ActiveRecordId);
        Assert.Equal(HudStateKind.Idle, coordinator.HudState.Kind);
        Assert.Empty(await vault.GetRecordingsAsync());
    }

    [Fact]
    public async Task ResetSilentWatchdogAsync_ClearsWarningAndUpdatesMicNameInHud()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { MicDeviceName = "Muted Headset" };
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        _ = await coordinator.IngestAudioDbfsAsync(-80.0f, 1.0);
        _ = await coordinator.IngestAudioDbfsAsync(-80.0f, 4.2);
        Assert.True(coordinator.HudState.SilentInputWarning);

        await coordinator.ResetSilentWatchdogAsync("Blue Yeti USB");
        Assert.False(coordinator.HudState.SilentInputWarning);
        Assert.Equal("Blue Yeti USB", coordinator.HudState.MicDeviceName);
    }

    [Fact]
    public async Task InFlightBackgroundRetry_DoesNotBlockStartingAndCancellingNewRecording()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { NextDurationSeconds = 1.0 };
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int attempt = 0;
        var provider = new FakeTranscriptionProvider
        {
            Handler = async _ =>
            {
                int current = Interlocked.Increment(ref attempt);
                if (current == 1)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.NetworkOffline, "Offline");
                }

                retryEntered.TrySetResult();
                await releaseRetry.Task;
                return new TranscriptionResult("raw", "補送完成文字。", ["zh-TW"], "gemini-flash", 40);
            },
        };

        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord failed = await coordinator.StopRecordingAndTranscribeAsync();
        Assert.Equal(RecordingStatus.RetryingScheduled, failed.Status);

        Task<RecordingRecord> retryTask = coordinator.RetryRecordingAsync(failed.Id);
        await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While background retry is blocked on network I/O, user MUST still be able to start & cancel a new recording immediately.
        RecordingRecord active = await coordinator.StartRecordingAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HudStateKind.Recording, coordinator.HudState.Kind);
        Assert.Equal(active.Id, coordinator.ActiveRecordId);

        releaseRetry.TrySetResult();
        RecordingRecord retried = await retryTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RecordingStatus.Completed, retried.Status);

        // Active recording HUD must still be intact.
        Assert.Equal(HudStateKind.Recording, coordinator.HudState.Kind);
        await coordinator.CancelRecordingAsync();
    }

    [Fact]
    public async Task HeaderOnly44ByteWav_IsRejectedAsAudioCorrupted()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        using var headerStream = new MemoryStream();
        Flowmingo.Core.Audio.WavHeaderHelper.WritePlaceholderHeader(headerStream);
        byte[] headerOnlyWav = headerStream.ToArray();
        Assert.Equal(44, headerOnlyWav.Length);

        var capture = new FakeAudioCaptureEngine
        {
            CustomFileBytes = headerOnlyWav,
            NextDurationSeconds = 0.0,
        };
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
    public async Task EmptyPolishedText_CompletesWithoutClobberingClipboard()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var provider = new FakeTranscriptionProvider
        {
            Handler = _ => Task.FromResult(new TranscriptionResult(string.Empty, string.Empty, [], "gemini-flash", 25)),
        };
        var inserter = new FakeTextInserter();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, new FakeAudioCaptureEngine(), new FakeFocusDetector(), inserter, new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord completed = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Equal(RecordingStatus.Completed, completed.Status);
        Assert.Empty(inserter.InsertedTexts);
    }
}

