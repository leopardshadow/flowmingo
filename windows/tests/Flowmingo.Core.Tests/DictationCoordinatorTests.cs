using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.StateMachine;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class DictationCoordinatorTests
{
    [Fact]
    public async Task NormalFlow_WriteAheadDbFirst_PastesWhenFocusedAndSameTargetApp()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { MicDeviceName = "Rode NT-USB", NextDurationSeconds = 3.4 };
        var compressor = new FakeAudioCompressor();
        var focus = new FakeFocusDetector { CurrentFocus = new FocusContext(true, "slack.exe:42") };
        var provider = new FakeTranscriptionProvider();
        var clock = new FakeClock();

        RecordingStatus? statusAtDeliveryTime = null;
        var inserter = new FakeTextInserter
        {
            OnInsertAsync = async _ =>
            {
                IReadOnlyList<RecordingRecord> all = await vault.GetRecordingsAsync();
                statusAtDeliveryTime = all[0].Status;
            },
        };

        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, focus, inserter, new FakeApiKeyProvider(), compressor, clock);

        List<HudState> hudHistory = [];
        using var coordinator = new DictationCoordinator(
            deps,
            onHudStateChanged: s =>
            {
                hudHistory.Add(s);
                return Task.CompletedTask;
            });

        // Start via hotkey tap.
        await coordinator.HandleHotkeyEventAsync(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 1.0));
        Assert.Equal(1, capture.StartPreRollCount);
        await coordinator.HandleHotkeyEventAsync(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 1.2));

        Guid activeId = Assert.NotNull(coordinator.ActiveRecordId);
        RecordingRecord? writeAhead = await vault.GetRecordingAsync(activeId);
        Assert.NotNull(writeAhead);
        Assert.Equal(RecordingStatus.Recording, writeAhead.Status);
        Assert.Equal("Rode NT-USB", writeAhead.MicDeviceName);

        // Stop via second tap.
        await coordinator.HandleHotkeyEventAsync(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 4.0));
        await coordinator.HandleHotkeyEventAsync(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 4.15));

        // DB-First invariant: record MUST already be Completed before text insertion runs!
        Assert.Equal(RecordingStatus.Completed, statusAtDeliveryTime);
        Assert.Equal(["明天下午 4 點開會。"], inserter.InsertedTexts);
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.Paste && e.Record?.Id == activeId);

        // Safe compression promoted .wav -> .m4a and removed old .wav.
        RecordingRecord? finalRecord = await vault.GetRecordingAsync(activeId);
        Assert.NotNull(finalRecord);
        Assert.Equal(AudioFormat.M4a, finalRecord.AudioFormat);
        Assert.True(File.Exists(vault.GetAudioFilePath($"{activeId}.m4a")));
        Assert.False(File.Exists(vault.GetAudioFilePath($"{activeId}.wav")));
        Assert.Contains(hudHistory, h => h.Kind == HudStateKind.Recording);
        Assert.Contains(hudHistory, h => h.Kind == HudStateKind.Transcribing);
        Assert.Contains(hudHistory, h => h.Kind == HudStateKind.Completed);
    }

    [Fact]
    public async Task CancelRecording_TwoSecondSplitRule_DiscardsUnderTwoSecondsAndSavesAtOrAboveTwoSeconds()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine();
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        // Case 1: < 2.0s -> deletes temp file and DB record.
        capture.NextDurationSeconds = 1.99;
        RecordingRecord shortRec = await coordinator.StartRecordingAsync();
        string shortPath = vault.GetAudioFilePath(shortRec.AudioRelativePath!);
        await coordinator.CancelRecordingAsync();

        Assert.Null(await vault.GetRecordingAsync(shortRec.Id));
        Assert.False(File.Exists(shortPath));
        Assert.Equal(HudStateKind.Idle, coordinator.HudState.Kind);
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.CancelledDiscarded);

        // Case 2: >= 2.0s -> saves as cancelledSaved and supports one-click TranscribeExistingAsync.
        capture.NextDurationSeconds = 2.0;
        RecordingRecord longRec = await coordinator.StartRecordingAsync();
        string longPath = vault.GetAudioFilePath(longRec.AudioRelativePath!);
        await coordinator.CancelRecordingAsync();

        RecordingRecord? saved = await vault.GetRecordingAsync(longRec.Id);
        Assert.NotNull(saved);
        Assert.Equal(RecordingStatus.CancelledSaved, saved.Status);
        Assert.True(File.Exists(longPath));
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.CancelledSaved && e.Record?.Id == longRec.Id);

        RecordingRecord transcribed = await coordinator.TranscribeExistingAsync(longRec.Id);
        Assert.Equal(RecordingStatus.Completed, transcribed.Status);
        Assert.Equal("明天下午 4 點開會。", transcribed.PolishedText);
    }

    [Fact]
    public async Task SilentMicWatchdog_UpdatesHudWithMicNameAfterThreeSecondsAndClearsOnVoice()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine { MicDeviceName = "Realtek Array Mic" };
        var deps = new DictationCoordinatorDependencies(
            vault, new FakeTranscriptionProvider(), capture, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        _ = await coordinator.StartRecordingAsync();
        Assert.False(coordinator.HudState.SilentInputWarning);
        Assert.Equal("Realtek Array Mic", coordinator.HudState.MicDeviceName);

        _ = await coordinator.IngestAudioDbfsAsync(-70.0f, 10.0);
        Assert.False(coordinator.HudState.SilentInputWarning);

        AudioMeterSnapshot warned = await coordinator.IngestAudioDbfsAsync(-68.0f, 13.0);
        Assert.True(warned.SilentInputWarning);
        Assert.True(coordinator.HudState.SilentInputWarning);
        Assert.Equal("Realtek Array Mic", coordinator.HudState.MicDeviceName);

        AudioMeterSnapshot cleared = await coordinator.IngestAudioDbfsAsync(-30.0f, 13.5);
        Assert.False(cleared.SilentInputWarning);
        Assert.False(coordinator.HudState.SilentInputWarning);
    }

    [Fact]
    public async Task DeliveryDecisions_NoInputFieldAndAppSwitch_NeverBlindPaste_ShowCopyPopup()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var capture = new FakeAudioCaptureEngine();
        var focus = new FakeFocusDetector();
        var inserter = new FakeTextInserter();
        var provider = new FakeTranscriptionProvider();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, focus, inserter, new FakeApiKeyProvider());
        using var coordinator = new DictationCoordinator(deps);

        // Case 1: Not in text input field -> ShowCopyPopup.
        focus.CurrentFocus = new FocusContext(IsTextInputFocused: false, TargetAppId: "explorer.exe:1");
        _ = await coordinator.StartRecordingAsync();
        RecordingRecord rec1 = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Empty(inserter.InsertedTexts);
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.ShowCopyPopup && e.Record?.Id == rec1.Id);

        // Case 2: Foreground app switched during transcription -> ShowCopyPopup (never blind paste).
        focus.CurrentFocus = new FocusContext(IsTextInputFocused: true, TargetAppId: "notepad.exe:10");
        provider.Handler = _ =>
        {
            focus.CurrentFocus = new FocusContext(IsTextInputFocused: true, TargetAppId: "chrome.exe:20");
            return Task.FromResult(new TranscriptionResult("raw", "polished", ["zh-TW"], "gemini-flash", 100));
        };

        _ = await coordinator.StartRecordingAsync();
        RecordingRecord rec2 = await coordinator.StopRecordingAndTranscribeAsync();

        Assert.Empty(inserter.InsertedTexts);
        Assert.Contains(coordinator.DeliveryEvents, e => e.Kind == DeliveryEventKind.ShowCopyPopup && e.Record?.Id == rec2.Id);
    }
}
