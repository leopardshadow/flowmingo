using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Storage;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Audio;
using Flowmingo.WinKit.Delivery;
using Flowmingo.WinKit.Hotkey;
using Flowmingo.WinKit.Settings;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class AppControllerEndToEndTests
{
    [Fact]
    public async Task StartupRunsCrashRecovery_RepairsCrashedWav_AndPopulatesHistory()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));

        Guid crashedId = Guid.NewGuid();
        string crashedRel = $"{crashedId:D}.wav";
        string crashedFull = vault.GetAudioFilePath(crashedRel);
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = crashedId,
            Status = RecordingStatus.Recording,
            AudioRelativePath = crashedRel,
            AudioFormat = AudioFormat.Wav,
            MicDeviceName = "USB Mic",
        });

        // Write crashed WAV without finalizing header.
        using (var writer = new StreamingWavFileWriter(crashedFull))
        {
            byte[] pcm = new byte[16_000 * 2]; // 1 second
            writer.WritePcm(pcm);
            writer.FlushToDisk();
        }

        using var harness = CreateHarness(temp, vault);
        await harness.Controller.InitializeAsync();

        Assert.NotNull(harness.Controller.LastCrashRecoveryReport);
        Assert.Contains(crashedId, harness.Controller.LastCrashRecoveryReport.RescuedRecordingIds);
        Assert.NotNull(harness.Controller.CrashRecoveryBanner);
        Assert.Contains(harness.Controller.Records, r => r.Id == crashedId);
        Assert.Equal(RecordingStatus.RetryingScheduled, harness.Controller.Records.First(r => r.Id == crashedId).Status);
        Assert.True(harness.NetworkMonitor.Started);
    }

    [Fact]
    public async Task FullDictationFlow_SilenceWarning_VoiceClearsWarning_CompressTranscribeAndPaste()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));

        var compressor = new SafeAudioCompressor(async (_, dst, ct) =>
        {
            await File.WriteAllBytesAsync(dst, "COMPRESSED-M4A-BYTES"u8.ToArray(), ct);
        });

        using var harness = CreateHarness(temp, vault, compressor: compressor);
        harness.Clipboard.CurrentText = "existing-clipboard";
        await harness.ApiKeyStore.SaveApiKeyAsync("valid-api-key");
        await harness.Controller.InitializeAsync();

        // Start recording via Right Alt tap.
        WinHotkeyHookDecision down1 = await harness.Controller.HandleHookEventAsync(
            new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, false, 10.0));
        Assert.Equal(1, harness.AudioCapture.PreRollStartCount);

        WinHotkeyHookDecision up1 = await harness.Controller.HandleHookEventAsync(
            new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, false, 10.12));
        Assert.True(up1.SuppressMenuActivation);
        Assert.Equal(HudStateKind.Recording, harness.Controller.HudState.Kind);
        Assert.False(harness.Controller.IsSilentWarningActive);

        // 3 seconds of silence triggers silent mic warning.
        await harness.Controller.IngestAudioMeterAsync(-80f, timestampSeconds: 1.0);
        await harness.Controller.IngestAudioMeterAsync(-75f, timestampSeconds: 4.1);
        Assert.True(harness.Controller.IsSilentWarningActive);
        Assert.True(harness.Controller.HudState.SilentInputWarning);

        // Voice arrives and clears silent warning immediately.
        await harness.Controller.IngestAudioMeterAsync(-18f, timestampSeconds: 4.5);
        Assert.False(harness.Controller.IsSilentWarningActive);
        Assert.False(harness.Controller.HudState.SilentInputWarning);
        Assert.Equal(FlowmingoAppController.WaveformBarCount, harness.Controller.WaveformLevels.Count);

        // Stop recording via second Right Alt tap -> compress -> transcribe -> DB-First -> paste.
        await harness.Controller.HandleHookEventAsync(
            new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, false, 15.0));
        await harness.Controller.HandleHookEventAsync(
            new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, false, 15.1));

        Assert.Equal(HudStateKind.Completed, harness.Controller.HudState.Kind);
        Assert.Single(harness.Controller.Records);
        RecordingRecord record = harness.Controller.Records[0];
        Assert.Equal(RecordingStatus.Completed, record.Status);
        Assert.Equal(AudioFormat.M4a, record.AudioFormat);
        Assert.Equal("明天下午兩點開會。", record.PolishedText);
        Assert.Equal(1, harness.InputSimulator.CtrlVCount);
        Assert.Equal("明天下午兩點開會。", harness.InputSimulator.ClipboardAtCtrlV[0]);
        Assert.Equal("existing-clipboard", harness.Clipboard.CurrentText);
        Assert.Null(harness.Controller.ActiveCopyPopup);
    }

    [Fact]
    public async Task QuickMicSwitchDuringSilentWarning_SwitchesDeviceAndClearsWarning()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using var harness = CreateHarness(temp, vault);
        await harness.Controller.InitializeAsync();

        await harness.Controller.StartRecordingAsync();
        await harness.Controller.IngestAudioMeterAsync(-90f, timestampSeconds: 0.0);
        await harness.Controller.IngestAudioMeterAsync(-90f, timestampSeconds: 3.2);
        Assert.True(harness.Controller.IsSilentWarningActive);

        string newMicName = await harness.Controller.SwitchMicrophoneAsync("mic-usb");

        Assert.Equal("USB Yeti Mic", newMicName);
        Assert.Equal("USB Yeti Mic", harness.Controller.ActiveMicName);
        Assert.False(harness.Controller.IsSilentWarningActive);
        Assert.False(harness.Controller.HudState.SilentInputWarning);
        Assert.Equal("USB Yeti Mic", harness.Controller.HudState.MicDeviceName);
        Assert.Contains("mic-usb", harness.AudioCapture.SwitchedMicrophoneIds);
        Assert.Equal("mic-usb", harness.SettingsStore.Load().PreferredMicrophoneId);
    }

    [Fact]
    public async Task CancelThresholdAndTranscribeCancelledRecording_WorksEndToEnd()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using var harness = CreateHarness(temp, vault);
        await harness.ApiKeyStore.SaveApiKeyAsync("valid-key");
        await harness.Controller.InitializeAsync();

        // < 2s cancel discards recording.
        harness.AudioCapture.NextDurationSeconds = 1.4;
        await harness.Controller.StartRecordingAsync();
        await harness.Controller.CancelRecordingAsync();
        Assert.Empty(harness.Controller.Records);

        // >= 2s cancel saves CancelledSaved record, and TranscribeRecordingAsync converts to Completed.
        harness.AudioCapture.NextDurationSeconds = 3.5;
        RecordingRecord started = await harness.Controller.StartRecordingAsync();
        await harness.Controller.CancelRecordingAsync();

        Assert.Single(harness.Controller.Records);
        Assert.Equal(RecordingStatus.CancelledSaved, harness.Controller.Records[0].Status);

        RecordingRecord transcribed = await harness.Controller.TranscribeRecordingAsync(started.Id);
        Assert.Equal(RecordingStatus.Completed, transcribed.Status);
        Assert.Equal("明天下午兩點開會。", transcribed.PolishedText);
        Assert.Equal(RecordingStatus.Completed, harness.Controller.Records[0].Status);
        // Delayed/manual re-transcription never auto-pastes blindly.
        Assert.Equal(0, harness.InputSimulator.CtrlVCount);
        Assert.NotNull(harness.Controller.LastBackgroundRetryNotification);
    }

    [Fact]
    public async Task BackgroundRetryWhileActivelyRecording_DoesNotClobberRecordingHud()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using var harness = CreateHarness(temp, vault);
        await harness.ApiKeyStore.SaveApiKeyAsync("valid-key");
        await harness.Controller.InitializeAsync();

        // Seed a retryable recording on disk.
        Guid retryId = Guid.NewGuid();
        string retryRel = $"{retryId:D}.wav";
        WavHeaderHelper.SynthesizeSpeechLikeWav(vault.GetAudioFilePath(retryRel), 1.0);
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = retryId,
            Status = RecordingStatus.RetryingScheduled,
            AudioRelativePath = retryRel,
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = new FileInfo(vault.GetAudioFilePath(retryRel)).Length,
            DurationSeconds = 1.0,
            NextRetryAt = harness.Clock.UtcNow.AddSeconds(-5),
        });

        // Start a brand-new active recording.
        RecordingRecord active = await harness.Controller.StartRecordingAsync();
        Assert.Equal(HudStateKind.Recording, harness.Controller.HudState.Kind);
        Assert.Equal(active.Id, harness.Controller.HudState.RecordId);

        // Background retry completes while active recording is in progress.
        await harness.Controller.RetryRecordingAsync(retryId);

        // Active recording HUD must remain intact!
        Assert.Equal(HudStateKind.Recording, harness.Controller.HudState.Kind);
        Assert.Equal(active.Id, harness.Controller.HudState.RecordId);
        Assert.NotNull(harness.Controller.LastBackgroundRetryNotification);
        Assert.Equal(retryId, harness.Controller.LastBackgroundRetryNotification.Record.Id);
        Assert.Equal(0, harness.InputSimulator.CtrlVCount);
    }

    [Fact]
    public async Task HistorySearchFilterAndDeletionModes_WorkAccurately()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using var harness = CreateHarness(temp, vault);

        Guid completedId = Guid.NewGuid();
        Guid retryId = Guid.NewGuid();
        Guid cancelledId = Guid.NewGuid();

        WavHeaderHelper.SynthesizeSpeechLikeWav(vault.GetAudioFilePath($"{completedId:D}.wav"), 1.0);
        WavHeaderHelper.SynthesizeSpeechLikeWav(vault.GetAudioFilePath($"{retryId:D}.wav"), 1.0);
        WavHeaderHelper.SynthesizeSpeechLikeWav(vault.GetAudioFilePath($"{cancelledId:D}.wav"), 2.5);

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = completedId,
            Status = RecordingStatus.Completed,
            AudioRelativePath = $"{completedId:D}.wav",
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 32_044,
            RawTranscript = "部署 Kubernetes 服務",
            PolishedText = "請部署 Kubernetes 服務。",
        });
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = retryId,
            Status = RecordingStatus.RetryingScheduled,
            AudioRelativePath = $"{retryId:D}.wav",
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 32_044,
            ErrorMessage = "network offline",
        });
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = cancelledId,
            Status = RecordingStatus.CancelledSaved,
            AudioRelativePath = $"{cancelledId:D}.wav",
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 80_044,
        });

        await harness.Controller.InitializeAsync();
        Assert.Equal(3, harness.Controller.FilteredRecords.Count);

        harness.Controller.SetHistoryFilter(HistoryFilter.PendingRetry);
        Assert.Single(harness.Controller.FilteredRecords);
        Assert.Equal(retryId, harness.Controller.FilteredRecords[0].Id);

        harness.Controller.SetHistoryFilter(HistoryFilter.Cancelled);
        Assert.Single(harness.Controller.FilteredRecords);
        Assert.Equal(cancelledId, harness.Controller.FilteredRecords[0].Id);

        harness.Controller.SetHistoryFilter(HistoryFilter.Completed);
        Assert.Single(harness.Controller.FilteredRecords);
        Assert.Equal(completedId, harness.Controller.FilteredRecords[0].Id);

        harness.Controller.SetHistoryFilter(HistoryFilter.All);
        harness.Controller.SetSearchQuery("Kubernetes");
        Assert.Single(harness.Controller.FilteredRecords);
        Assert.Equal(completedId, harness.Controller.FilteredRecords[0].Id);
        harness.Controller.SetSearchQuery(string.Empty);

        // DeleteAudioOnly preserves text transcript while removing disk audio.
        await harness.Controller.DeleteAudioOnlyAsync(completedId);
        RecordingRecord? afterAudioDelete = await vault.GetRecordingAsync(completedId);
        Assert.NotNull(afterAudioDelete);
        Assert.Null(afterAudioDelete.AudioRelativePath);
        Assert.Equal("請部署 Kubernetes 服務。", afterAudioDelete.PolishedText);
        Assert.False(File.Exists(vault.GetAudioFilePath($"{completedId:D}.wav")));

        // DeleteRecord removes single record completely.
        await harness.Controller.DeleteRecordAsync(cancelledId);
        Assert.Null(await vault.GetRecordingAsync(cancelledId));
        Assert.False(File.Exists(vault.GetAudioFilePath($"{cancelledId:D}.wav")));

        // Batch delete removes remaining records.
        int deleted = await harness.Controller.DeleteRecordsBatchAsync([completedId, retryId], AudioDeletionMode.DeleteRecordAndAudio);
        Assert.Equal(2, deleted);
        Assert.Empty(harness.Controller.Records);
    }

    [Fact]
    public async Task TestConnectionAsync_DistinguishesValid_AuthInvalid_AndNetworkError()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        var httpClient = new FakeHttpClientAdapter();
        var tester = new GeminiConnectionTester(httpClient);
        using var harness = CreateHarness(temp, vault, connectionTester: tester);
        await harness.Controller.InitializeAsync();

        // Missing API key -> AuthInvalid without hitting network.
        ConnectionTestResult missingKey = await harness.Controller.TestConnectionAsync();
        Assert.False(missingKey.IsSuccess);
        Assert.Equal(TranscriptionErrorKind.AuthInvalid, missingKey.ErrorKind);
        Assert.Empty(httpClient.Requests);

        // HTTP 200 -> Success.
        httpClient.Handler = (_, _) => Task.FromResult(new HttpResponseData(200, """{"name":"models/gemini-3.5-flash-lite"}"""u8.ToArray()));
        ConnectionTestResult valid = await harness.Controller.TestConnectionAsync("valid-key", "gemini-3.5-flash-lite");
        Assert.True(valid.IsSuccess);
        Assert.Null(valid.ErrorKind);
        Assert.Single(httpClient.Requests);
        Assert.Contains("models/gemini-3.5-flash-lite", httpClient.Requests[0].Endpoint.AbsoluteUri, StringComparison.Ordinal);

        // HTTP 401 -> AuthInvalid.
        httpClient.Handler = (_, _) => Task.FromResult(new HttpResponseData(401, """{"error":{"message":"API_KEY_INVALID"}}"""u8.ToArray()));
        ConnectionTestResult authFail = await harness.Controller.TestConnectionAsync("bad-key", "gemini-3.5-flash-lite");
        Assert.False(authFail.IsSuccess);
        Assert.Equal(TranscriptionErrorKind.AuthInvalid, authFail.ErrorKind);

        // Network exception -> NetworkOffline.
        httpClient.Handler = (_, _) => throw new HttpRequestException("No such host is known");
        ConnectionTestResult networkFail = await harness.Controller.TestConnectionAsync("valid-key", "gemini-3.5-flash-lite");
        Assert.False(networkFail.IsSuccess);
        Assert.Equal(TranscriptionErrorKind.NetworkOffline, networkFail.ErrorKind);
    }

    [Fact]
    public async Task CopyPopupShownWhenNotFocusedOrUipiElevated()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using var harness = CreateHarness(temp, vault);
        await harness.ApiKeyStore.SaveApiKeyAsync("valid-key");
        await harness.Controller.InitializeAsync();

        harness.FocusDetector.CurrentSnapshot = new WinFocusSnapshot(
            IsTextInputFocused: true,
            TargetAppId: "wt.exe:0x9000",
            ForegroundWindowHandle: 0x9000,
            ForegroundProcessId: 900,
            IsTargetElevated: true);

        await harness.Controller.StartRecordingAsync();
        await harness.Controller.StopRecordingAndTranscribeAsync();

        Assert.Equal(0, harness.InputSimulator.CtrlVCount);
        Assert.NotNull(harness.Controller.ActiveCopyPopup);
        Assert.Equal(CopyPopupReason.TargetWindowElevated, harness.Controller.ActiveCopyPopup.Reason);
        Assert.Equal("明天下午兩點開會。", harness.Controller.ActiveCopyPopup.Record.PolishedText);
    }

    private static ControllerHarness CreateHarness(
        TempTestDirectory temp,
        SqliteRecordingVault vault,
        IAudioCompressor? compressor = null,
        IConnectionTester? connectionTester = null) =>
        new(temp, vault, compressor, connectionTester);

    private sealed class ControllerHarness : IDisposable
    {
        public ControllerHarness(
            TempTestDirectory temp,
            SqliteRecordingVault vault,
            IAudioCompressor? compressor,
            IConnectionTester? connectionTester)
        {
            Clock = new FakeClock();
            AudioCapture = new FakeWinAudioCaptureEngine();
            FocusDetector = new FakeWinFocusDetector();
            Clipboard = new FakeClipboardAdapter();
            InputSimulator = new FakeInputSimulator(Clipboard);
            var paster = new TransientClipboardPaster(
                Clipboard,
                InputSimulator,
                FocusDetector.GetFocusSnapshotAsync,
                restoreClipboard: true,
                restoreDelay: TimeSpan.Zero);
            Provider = new FakeTranscriptionProvider();
            ApiKeyStore = new ProtectedFileApiKeyStore(temp.Combine("api.key"), new FakeDataProtector());
            SettingsStore = new JsonAppSettingsStore(temp.Combine("settings.json"));
            NetworkMonitor = new FakeNetworkMonitor();
            Startup = new FakeStartupRegistrationService();

            var deps = new FlowmingoAppControllerDependencies(
                vault: vault,
                provider: Provider,
                audioCapture: AudioCapture,
                focusDetector: FocusDetector,
                textInserter: paster,
                clipboard: Clipboard,
                apiKeyStore: ApiKeyStore,
                settingsStore: SettingsStore,
                audioCompressor: compressor,
                networkMonitor: NetworkMonitor,
                startupRegistration: Startup,
                connectionTester: connectionTester,
                clock: Clock);

            Controller = new FlowmingoAppController(deps);
        }

        public FlowmingoAppController Controller { get; }
        public FakeClock Clock { get; }
        public FakeWinAudioCaptureEngine AudioCapture { get; }
        public FakeWinFocusDetector FocusDetector { get; }
        public FakeClipboardAdapter Clipboard { get; }
        public FakeInputSimulator InputSimulator { get; }
        public FakeTranscriptionProvider Provider { get; }
        public ProtectedFileApiKeyStore ApiKeyStore { get; }
        public JsonAppSettingsStore SettingsStore { get; }
        public FakeNetworkMonitor NetworkMonitor { get; }
        public FakeStartupRegistrationService Startup { get; }

        public void Dispose()
        {
            Controller.Dispose();
            NetworkMonitor.Dispose();
        }
    }
}
