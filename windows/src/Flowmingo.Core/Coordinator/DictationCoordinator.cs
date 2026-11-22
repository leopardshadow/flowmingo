using System.Diagnostics.CodeAnalysis;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.Core.StateMachine;
using Flowmingo.Core.Storage;

namespace Flowmingo.Core.Coordinator;

/// <summary>
/// Orchestrates Zero-Audio-Loss recording, transcription, retry recovery, and smart output delivery.
/// </summary>
public sealed class DictationCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly DictationCoordinatorDependencies _dependencies;
    private readonly Func<HudState, Task>? _onHudStateChanged;
    private readonly Func<DeliveryEvent, Task>? _onDeliveryEvent;
    private readonly HotkeyStateMachine _hotkeyMachine;
    private readonly SilentMicWatchdog _silentWatchdog = new();
    private readonly List<DeliveryEvent> _deliveryEvents = [];
    private readonly HashSet<Guid> _inFlightTranscriptions = [];

    private HudState _hudState = HudState.Idle();
    private Guid? _activeRecordId;
    private string? _activeMicDeviceName;
    private NetworkConnectivity _connectivity = NetworkConnectivity.Online;

    public DictationCoordinator(
        DictationCoordinatorDependencies dependencies,
        Func<HudState, Task>? onHudStateChanged = null,
        Func<DeliveryEvent, Task>? onDeliveryEvent = null)
    {
        _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
        _onHudStateChanged = onHudStateChanged;
        _onDeliveryEvent = onDeliveryEvent;
        _hotkeyMachine = new HotkeyStateMachine(dependencies.TriggerKey);
    }

    public HudState HudState
    {
        get
        {
            lock (_stateLock)
            {
                return _hudState;
            }
        }
    }

    public IReadOnlyList<DeliveryEvent> DeliveryEvents
    {
        get
        {
            lock (_stateLock)
            {
                return _deliveryEvents.ToArray();
            }
        }
    }

    public Guid? ActiveRecordId
    {
        get
        {
            lock (_stateLock)
            {
                return _activeRecordId;
            }
        }
    }

    public NetworkConnectivity Connectivity
    {
        get
        {
            lock (_stateLock)
            {
                return _connectivity;
            }
        }
    }

    public void SetTriggerKey(HotkeyTriggerKey triggerKey)
    {
        lock (_stateLock)
        {
            _hotkeyMachine.SetTriggerKey(triggerKey);
        }
    }

    public Task<CrashRecoveryReport> BootstrapAsync(CancellationToken cancellationToken = default) =>
        _dependencies.Vault.RecoverOnStartupAsync(_dependencies.Clock.UtcNow, cancellationToken);

    public async Task HandleHotkeyEventAsync(HotkeyKeyEvent keyEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);

        HotkeyAction action;
        lock (_stateLock)
        {
            action = _hotkeyMachine.Handle(keyEvent);
        }

        switch (action)
        {
            case HotkeyAction.None:
                return;
            case HotkeyAction.StartPreRoll:
                await _dependencies.AudioCapture.StartPreRollAsync(cancellationToken);
                return;
            case HotkeyAction.DiscardPreRoll:
                await _dependencies.AudioCapture.DiscardPreRollAsync(cancellationToken);
                return;
            case HotkeyAction.StartRecording:
                _ = await StartRecordingAsync(cancellationToken);
                return;
            case HotkeyAction.StopRecording:
                _ = await StopRecordingAndTranscribeAsync(cancellationToken);
                return;
            case HotkeyAction.CancelRecording:
                await CancelRecordingAsync(cancellationToken);
                return;
        }
    }

    public Task<AudioMeterSnapshot> IngestAudioSamplesAsync(
        ReadOnlyMemory<float> samples,
        double timestampSeconds,
        CancellationToken cancellationToken = default)
    {
        float dbfs = SilentMicWatchdog.ComputeRmsDbfs(samples.Span);
        return IngestAudioDbfsAsync(dbfs, timestampSeconds, cancellationToken);
    }

    public async Task<AudioMeterSnapshot> IngestAudioDbfsAsync(
        float rmsDbfs,
        double timestampSeconds,
        CancellationToken cancellationToken = default)
    {
        AudioMeterSnapshot snapshot;
        HudState? nextHud = null;

        lock (_stateLock)
        {
            snapshot = _silentWatchdog.IngestDbfs(rmsDbfs, timestampSeconds);
            if (_activeRecordId.HasValue && _hudState.Kind == HudStateKind.Recording)
            {
                HudState candidate = HudState.Recording(
                    _activeRecordId.Value,
                    _activeMicDeviceName,
                    snapshot.SilentInputWarning);
                if (candidate != _hudState)
                {
                    _hudState = candidate;
                    nextHud = candidate;
                }
            }
        }

        if (nextHud is not null && _onHudStateChanged is not null)
        {
            await _onHudStateChanged(nextHud);
        }

        return snapshot;
    }

    public async Task ResetSilentWatchdogAsync(string micDeviceName, CancellationToken cancellationToken = default)
    {
        HudState? nextHud = null;
        lock (_stateLock)
        {
            _silentWatchdog.Reset();
            _activeMicDeviceName = micDeviceName;
            if (_activeRecordId.HasValue && _hudState.Kind == HudStateKind.Recording)
            {
                HudState candidate = HudState.Recording(_activeRecordId.Value, micDeviceName, silentInputWarning: false);
                _hudState = candidate;
                nextHud = candidate;
            }
        }

        if (nextHud is not null && _onHudStateChanged is not null)
        {
            await _onHudStateChanged(nextHud);
        }
    }

    public async Task<RecordingRecord> StartRecordingAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            DateTimeOffset now = _dependencies.Clock.UtcNow;
            Guid recordId = Guid.NewGuid();
            AudioFormat audioFormat = _dependencies.RecordingAudioFormat;
            string relativePath = $"{recordId:D}.{audioFormat.GetFileExtension()}";
            string audioFilePath = _dependencies.Vault.GetAudioFilePath(relativePath);
            FocusContext focusContext = await _dependencies.FocusDetector.GetCurrentFocusAsync(cancellationToken);

            var record = new RecordingRecord
            {
                Id = recordId,
                CreatedAt = now,
                UpdatedAt = now,
                Status = RecordingStatus.Recording,
                AudioRelativePath = relativePath,
                AudioFormat = audioFormat,
                TargetAppBundleId = focusContext.TargetAppId,
            };

            // Zero Audio Loss Invariant 1: Write-ahead DB row before/as audio streams to disk.
            await _dependencies.Vault.InsertRecordingAsync(record, cancellationToken);

            AudioCaptureStartInfo startInfo;
            try
            {
                startInfo = await _dependencies.AudioCapture.StartRecordingAsync(audioFilePath, cancellationToken);
            }
            catch
            {
                try
                {
                    await _dependencies.Vault.DeleteRecordAsync(recordId, cancellationToken);
                }
                catch (VaultException)
                {
                    // Best-effort cleanup of failed write-ahead row.
                }

                ClearActiveRecordingContext();
                await UpdateHudAsync(HudState.Idle());
                throw;
            }

            record = record with
            {
                MicDeviceName = startInfo.MicDeviceName,
                UpdatedAt = _dependencies.Clock.UtcNow,
            };
            await _dependencies.Vault.UpdateRecordingAsync(record, cancellationToken);

            lock (_stateLock)
            {
                _activeRecordId = recordId;
                _activeMicDeviceName = startInfo.MicDeviceName;
                _silentWatchdog.Reset();
                _hotkeyMachine.SetMode(HotkeySessionMode.Recording);
            }

            await UpdateHudAsync(HudState.Recording(recordId, startInfo.MicDeviceName, silentInputWarning: false));
            return record;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RecordingRecord> StopRecordingAndTranscribeAsync(CancellationToken cancellationToken = default)
    {
        Guid recordIdToTranscribe;
        string? stopTargetAppId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Guid? currentActiveId = ActiveRecordId;
            if (!currentActiveId.HasValue)
            {
                throw new VaultException(VaultErrorKind.RecordNotFound, "No active recording to stop.");
            }

            RecordingRecord record = await _dependencies.Vault.GetRecordingAsync(currentActiveId.Value, cancellationToken)
                ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {currentActiveId.Value} not found.");

            FocusContext stopFocus = await _dependencies.FocusDetector.GetCurrentFocusAsync(cancellationToken);
            AudioCaptureStopInfo stopInfo = await _dependencies.AudioCapture.StopRecordingAsync(cancellationToken);
            ClearActiveRecordingContext();

            long actualSize = GetValidatedAudioSizeBytes(record, stopInfo.FileSizeBytes);
            DateTimeOffset now = _dependencies.Clock.UtcNow;
            record = record with
            {
                DurationSeconds = stopInfo.DurationSeconds,
                AudioSizeBytes = actualSize,
                TargetAppBundleId = stopFocus.TargetAppId,
                UpdatedAt = now,
            };

            // Zero Audio Loss Invariant 2: Verify file exists and contains > 0 audio bytes before advancing to recordedPending.
            if (actualSize <= 0)
            {
                record = record with
                {
                    Status = RecordingStatus.FailedActionRequired,
                    ErrorKind = TranscriptionErrorKind.AudioCorrupted,
                    ErrorMessage = "Recorded audio file is missing or 0 bytes",
                };
                await _dependencies.Vault.UpdateRecordingAsync(record, cancellationToken);
                await UpdateHudAsync(HudState.ActionRequired(
                    record.Id,
                    TranscriptionErrorKind.AudioCorrupted,
                    record.ErrorMessage));
                await EmitAsync(DeliveryEvent.TranscriptionActionRequired(record, TranscriptionErrorKind.AudioCorrupted));
                return record;
            }

            record = record with { Status = RecordingStatus.RecordedPending };
            await _dependencies.Vault.UpdateRecordingAsync(record, cancellationToken);
            recordIdToTranscribe = record.Id;
            stopTargetAppId = stopFocus.TargetAppId;
        }
        finally
        {
            _gate.Release();
        }

        // Release _gate BEFORE network transcription so the user can immediately start another recording
        // without waiting on a 45-second HTTP request.
        return await TranscribeRecordWithDedupAsync(
            recordIdToTranscribe,
            isDelayedRetry: false,
            originalTargetAppId: stopTargetAppId,
            cancellationToken);
    }

    public async Task CancelRecordingAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Guid? currentActiveId = ActiveRecordId;
            if (!currentActiveId.HasValue)
            {
                ClearActiveRecordingContext();
                await UpdateHudAsync(HudState.Idle());
                return;
            }

            RecordingRecord? record = await _dependencies.Vault.GetRecordingAsync(currentActiveId.Value, cancellationToken);
            if (record is null)
            {
                ClearActiveRecordingContext();
                await UpdateHudAsync(HudState.Idle());
                return;
            }

            AudioCaptureStopInfo stopInfo = await _dependencies.AudioCapture.CancelRecordingAsync(cancellationToken);
            ClearActiveRecordingContext();

            if (stopInfo.DurationSeconds < _dependencies.CancelSaveThresholdSeconds)
            {
                await _dependencies.Vault.DeleteRecordAsync(record.Id, cancellationToken);
                await UpdateHudAsync(HudState.Idle());
                await EmitAsync(DeliveryEvent.CancelledDiscarded());
            }
            else
            {
                long actualSize = GetValidatedAudioSizeBytes(record, stopInfo.FileSizeBytes);
                RecordingRecord saved = record with
                {
                    Status = RecordingStatus.CancelledSaved,
                    DurationSeconds = stopInfo.DurationSeconds,
                    AudioSizeBytes = actualSize,
                    UpdatedAt = _dependencies.Clock.UtcNow,
                };
                await _dependencies.Vault.UpdateRecordingAsync(saved, cancellationToken);
                await UpdateHudAsync(HudState.Idle());
                await EmitAsync(DeliveryEvent.CancelledSaved(saved));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<RecordingRecord> TranscribeExistingAsync(Guid recordId, CancellationToken cancellationToken = default) =>
        RetryRecordingAsync(recordId, cancellationToken);

    public async Task<RecordingRecord> RetryRecordingAsync(Guid recordId, CancellationToken cancellationToken = default)
    {
        RecordingRecord record = await _dependencies.Vault.GetRecordingAsync(recordId, cancellationToken)
            ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {recordId} not found.");

        lock (_stateLock)
        {
            if (!_inFlightTranscriptions.Add(recordId))
            {
                return record;
            }
        }

        try
        {
            RecordingRecord pending = record with
            {
                Status = RecordingStatus.RecordedPending,
                UpdatedAt = _dependencies.Clock.UtcNow,
            };
            await _dependencies.Vault.UpdateRecordingAsync(pending, cancellationToken);

            return await TranscribeRecordLockedAsync(
                recordId,
                isDelayedRetry: true,
                originalTargetAppId: null,
                cancellationToken);
        }
        finally
        {
            lock (_stateLock)
            {
                _ = _inFlightTranscriptions.Remove(recordId);
            }
        }
    }

    private async Task<RecordingRecord> TranscribeRecordWithDedupAsync(
        Guid recordId,
        bool isDelayedRetry,
        string? originalTargetAppId,
        CancellationToken cancellationToken)
    {
        bool acquired;
        lock (_stateLock)
        {
            acquired = _inFlightTranscriptions.Add(recordId);
        }

        if (!acquired)
        {
            return await _dependencies.Vault.GetRecordingAsync(recordId, cancellationToken)
                ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {recordId} not found.");
        }

        try
        {
            return await TranscribeRecordLockedAsync(
                recordId,
                isDelayedRetry,
                originalTargetAppId,
                cancellationToken);
        }
        finally
        {
            lock (_stateLock)
            {
                _ = _inFlightTranscriptions.Remove(recordId);
            }
        }
    }

    public async Task<IReadOnlyList<RecordingRecord>> HandleConnectivityChangeAsync(
        NetworkConnectivity newConnectivity,
        CancellationToken cancellationToken = default)
    {
        bool becameOnline;
        lock (_stateLock)
        {
            becameOnline = _connectivity == NetworkConnectivity.Offline && newConnectivity == NetworkConnectivity.Online;
            _connectivity = newConnectivity;
        }

        if (!becameOnline)
        {
            return Array.Empty<RecordingRecord>();
        }

        IReadOnlyList<RecordingRecord> pending = await _dependencies.Vault.GetRetryableRecordingsAsync(cancellationToken);
        List<RecordingRecord> results = [];
        foreach (RecordingRecord record in pending)
        {
            results.Add(await RetryRecordingAsync(record.Id, cancellationToken));
        }

        return results;
    }

    public async Task<IReadOnlyList<RecordingRecord>> ProcessDueRetriesAsync(
        CancellationToken cancellationToken = default)
    {
        if (Connectivity != NetworkConnectivity.Online)
        {
            return Array.Empty<RecordingRecord>();
        }

        DateTimeOffset now = _dependencies.Clock.UtcNow;
        IReadOnlyList<RecordingRecord> pending = await _dependencies.Vault.GetRetryableRecordingsAsync(cancellationToken);
        List<RecordingRecord> results = [];
        foreach (RecordingRecord record in pending)
        {
            bool isDue = !record.NextRetryAt.HasValue || record.NextRetryAt.Value <= now;
            if (!isDue)
            {
                continue;
            }

            results.Add(await RetryRecordingAsync(record.Id, cancellationToken));
        }

        return results;
    }

    public void Dispose() => _gate.Dispose();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Zero Audio Loss boundary: all transcription failures must be captured and classified into retry or action-required states.")]
    private async Task<RecordingRecord> TranscribeRecordLockedAsync(
        Guid id,
        bool isDelayedRetry,
        string? originalTargetAppId,
        CancellationToken cancellationToken)
    {
        RecordingRecord record = await _dependencies.Vault.GetRecordingAsync(id, cancellationToken)
            ?? throw new VaultException(VaultErrorKind.RecordNotFound, $"Recording {id} not found.");

        record = record with
        {
            Status = RecordingStatus.Transcribing,
            UpdatedAt = _dependencies.Clock.UtcNow,
        };
        await _dependencies.Vault.UpdateRecordingAsync(record, cancellationToken);

        if (!isDelayedRetry && ShouldUpdateHud(record.Id, isDelayedRetry: false))
        {
            await UpdateHudAsync(HudState.Transcribing(record.Id));
        }

        string? tempCompressedPath = null;
        try
        {
            PreparedUploadAudio prepared = await PrepareUploadAudioAsync(record, cancellationToken);
            tempCompressedPath = prepared.TempCompressedPath;

            TranscriptionResult result = await ExecuteTranscriptionRequestAsync(prepared, cancellationToken);
            RecordingRecord completed = await PersistCompletionAndPromoteAudioAsync(
                record,
                result,
                tempCompressedPath,
                cancellationToken);
            tempCompressedPath = null;

            await DeliverOutputAsync(completed, isDelayedRetry, originalTargetAppId, cancellationToken);
            return completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(tempCompressedPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempCompressedPath);
            return await HandleTranscriptionFailureAsync(record, ex, isDelayedRetry, cancellationToken);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Zero Audio Loss boundary: any optional audio compression failure falls back to original WAV/CAF.")]
    private async Task<PreparedUploadAudio> PrepareUploadAudioAsync(
        RecordingRecord record,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.AudioRelativePath) || !record.AudioFormat.HasValue)
        {
            throw new TranscriptionException(TranscriptionErrorKind.AudioCorrupted, "Audio path missing");
        }

        string sourcePath = _dependencies.Vault.GetAudioFilePath(record.AudioRelativePath);
        AudioFormat sourceFormat = record.AudioFormat.Value;

        if ((sourceFormat is AudioFormat.Wav or AudioFormat.Caf) && _dependencies.AudioCompressor is not null)
        {
            string tempRelativePath = $"{record.Id:D}.tmp.m4a";
            string tempPath = _dependencies.Vault.GetAudioFilePath(tempRelativePath);
            TryDeleteFile(tempPath);

            try
            {
                await _dependencies.AudioCompressor.CompressToM4aAsync(sourcePath, tempPath, cancellationToken);
                if (File.Exists(tempPath))
                {
                    byte[] compressedBytes = await File.ReadAllBytesAsync(tempPath, cancellationToken);
                    if (compressedBytes.Length > 0)
                    {
                        return new PreparedUploadAudio(compressedBytes, AudioFormat.M4a, tempPath);
                    }
                }

                TryDeleteFile(tempPath);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception)
            {
                TryDeleteFile(tempPath);
                // Safe fallback to original uncompressed file.
            }
        }

        byte[] originalData;
        try
        {
            originalData = await File.ReadAllBytesAsync(sourcePath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TranscriptionException(
                TranscriptionErrorKind.AudioCorrupted,
                "Unable to read audio file on disk",
                innerException: ex);
        }

        if (originalData.Length == 0)
        {
            throw new TranscriptionException(TranscriptionErrorKind.AudioCorrupted, "Audio file is empty");
        }

        return new PreparedUploadAudio(originalData, sourceFormat, null);
    }

    private async Task<TranscriptionResult> ExecuteTranscriptionRequestAsync(
        PreparedUploadAudio prepared,
        CancellationToken cancellationToken)
    {
        string? apiKey = await _dependencies.ApiKeyProvider.GetApiKeyAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new TranscriptionException(TranscriptionErrorKind.AuthInvalid, "Gemini API Key is not configured");
        }

        IReadOnlyList<DictionaryEntry> dictionary = await _dependencies.Vault.GetDictionaryEntriesAsync(
            enabledOnly: true,
            cancellationToken);
        var request = new TranscriptionRequest(
            AudioData: prepared.Data,
            AudioFormat: prepared.Format,
            DictionaryEntries: dictionary,
            ApiKey: apiKey.Trim());
        return await _dependencies.Provider.TranscribeAsync(request, cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Zero Audio Loss Invariant 4: promotion failure preserves original WAV/CAF without failing completed transcript.")]
    private async Task<RecordingRecord> PersistCompletionAndPromoteAudioAsync(
        RecordingRecord record,
        TranscriptionResult result,
        string? tempCompressedPath,
        CancellationToken cancellationToken)
    {
        RecordingRecord completed = record with
        {
            Status = RecordingStatus.Completed,
            RawTranscript = result.RawTranscript,
            PolishedText = result.PolishedText,
            DetectedLanguages = result.DetectedLanguages,
            ProviderId = result.ProviderId,
            LatencyMs = result.LatencyMs,
            ErrorKind = null,
            ErrorMessage = null,
            NextRetryAt = null,
            UpdatedAt = _dependencies.Clock.UtcNow,
        };

        // Zero Audio Loss Invariant 5: DB-First before any paste/popup or audio file swap.
        await _dependencies.Vault.UpdateRecordingAsync(completed, cancellationToken);

        if (!string.IsNullOrEmpty(tempCompressedPath)
            && completed.AudioFormat is AudioFormat.Wav or AudioFormat.Caf)
        {
            string finalRelativePath = $"{completed.Id:D}.m4a";
            string finalPath = _dependencies.Vault.GetAudioFilePath(finalRelativePath);
            try
            {
                File.Move(tempCompressedPath, finalPath, overwrite: true);
                completed = await _dependencies.Vault.SwapAudioFileAsync(
                    completed.Id,
                    finalRelativePath,
                    AudioFormat.M4a,
                    cancellationToken);
            }
            catch (Exception)
            {
                TryDeleteFile(tempCompressedPath);
                // Safe fallback: preserve original .wav/.caf without failing completed transcript.
            }
        }

        return completed;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "UIPI/clipboard text insertion failures must safely fall back to Copy Popup so text is never lost.")]
    private async Task DeliverOutputAsync(
        RecordingRecord completed,
        bool isDelayedRetry,
        string? originalTargetAppId,
        CancellationToken cancellationToken)
    {
        if (ShouldUpdateHud(completed.Id, isDelayedRetry))
        {
            await UpdateHudAsync(HudState.Completed(completed.Id));
        }

        if (isDelayedRetry)
        {
            await EmitAsync(DeliveryEvent.BackgroundRetryCompleted(completed));
            return;
        }

        FocusContext currentFocus = await _dependencies.FocusDetector.GetCurrentFocusAsync(cancellationToken);
        if (!string.IsNullOrEmpty(originalTargetAppId)
            && !string.Equals(currentFocus.TargetAppId, originalTargetAppId, StringComparison.Ordinal))
        {
            await EmitAsync(DeliveryEvent.ShowCopyPopup(completed));
            return;
        }

        if (!currentFocus.IsTextInputFocused)
        {
            await EmitAsync(DeliveryEvent.ShowCopyPopup(completed));
            return;
        }

        string textToInsert = completed.PolishedText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(textToInsert))
        {
            // Silent audio returns empty text per shared-spec; do not clobber clipboard or paste empty string.
            return;
        }

        try
        {
            await _dependencies.TextInserter.InsertTextAsync(textToInsert, cancellationToken);
            await EmitAsync(DeliveryEvent.Paste(completed));
        }
        catch (Exception)
        {
            await EmitAsync(DeliveryEvent.ShowCopyPopup(completed));
        }
    }

    private async Task<RecordingRecord> HandleTranscriptionFailureAsync(
        RecordingRecord record,
        Exception exception,
        bool isDelayedRetry,
        CancellationToken cancellationToken)
    {
        TranscriptionException transcriptionError = GeminiAudioProvider.MapTransportError(exception);
        DateTimeOffset now = _dependencies.Clock.UtcNow;
        RetryDecision decision = _dependencies.RetryPolicy.Decide(
            transcriptionError.Kind,
            record.RetryCount,
            now);

        RecordingRecord updated = record with
        {
            Status = decision.NextStatus,
            ErrorKind = transcriptionError.Kind,
            ErrorMessage = transcriptionError.Message,
            NextRetryAt = decision.NextRetryAt,
            RetryCount = decision.NextStatus == RecordingStatus.RetryingScheduled
                ? record.RetryCount + 1
                : record.RetryCount,
            UpdatedAt = now,
        };
        await _dependencies.Vault.UpdateRecordingAsync(updated, cancellationToken);

        bool canUpdateHud = ShouldUpdateHud(updated.Id, isDelayedRetry);
        if (decision.NextStatus == RecordingStatus.RetryingScheduled)
        {
            if (canUpdateHud)
            {
                await UpdateHudAsync(HudState.Retrying(
                    updated.Id,
                    transcriptionError.Kind,
                    transcriptionError.Message,
                    decision.NextRetryAt));
            }

            await EmitAsync(DeliveryEvent.TranscriptionScheduledForRetry(updated, transcriptionError.Kind));
        }
        else
        {
            if (canUpdateHud)
            {
                await UpdateHudAsync(HudState.ActionRequired(
                    updated.Id,
                    transcriptionError.Kind,
                    transcriptionError.Message));
            }

            await EmitAsync(DeliveryEvent.TranscriptionActionRequired(updated, transcriptionError.Kind));
        }

        return updated;
    }

    private long GetValidatedAudioSizeBytes(RecordingRecord record, long reportedSize)
    {
        if (string.IsNullOrWhiteSpace(record.AudioRelativePath))
        {
            return 0;
        }

        string fullPath = _dependencies.Vault.GetAudioFilePath(record.AudioRelativePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            return 0;
        }

        long diskSize = info.Length;
        if (diskSize <= 0)
        {
            return Math.Min(0, reportedSize);
        }

        if (record.AudioFormat == AudioFormat.Wav)
        {
            WavFileInfo? wavInfo = WavHeaderHelper.ReadWavInfo(fullPath);
            if (wavInfo is not null && wavInfo.DataSizeBytes <= 0)
            {
                return 0;
            }
        }

        return diskSize;
    }

    private void ClearActiveRecordingContext()
    {
        lock (_stateLock)
        {
            _activeRecordId = null;
            _activeMicDeviceName = null;
            _silentWatchdog.Reset();
            _hotkeyMachine.SetMode(HotkeySessionMode.Idle);
        }
    }

    private bool ShouldUpdateHud(Guid recordId, bool isDelayedRetry)
    {
        lock (_stateLock)
        {
            if (_activeRecordId.HasValue && _activeRecordId.Value != recordId)
            {
                return false;
            }

            if (isDelayedRetry && _hudState.Kind is HudStateKind.Recording or HudStateKind.Transcribing)
            {
                return false;
            }

            return true;
        }
    }

    private async Task UpdateHudAsync(HudState state)
    {
        lock (_stateLock)
        {
            _hudState = state;
        }

        if (_onHudStateChanged is not null)
        {
            await _onHudStateChanged(state);
        }
    }

    private async Task EmitAsync(DeliveryEvent deliveryEvent)
    {
        lock (_stateLock)
        {
            _deliveryEvents.Add(deliveryEvent);
        }

        if (_onDeliveryEvent is not null)
        {
            await _onDeliveryEvent(deliveryEvent);
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed record PreparedUploadAudio(
        ReadOnlyMemory<byte> Data,
        AudioFormat Format,
        string? TempCompressedPath);
}
