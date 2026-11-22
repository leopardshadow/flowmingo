using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.Core.StateMachine;
using Flowmingo.Core.Storage;
using Flowmingo.WinKit.Audio;
using Flowmingo.WinKit.Delivery;
using Flowmingo.WinKit.Hotkey;
using Flowmingo.WinKit.Settings;

namespace Flowmingo.WinKit.App;

public enum HistoryFilter
{
    All,
    PendingRetry,
    Cancelled,
    Completed,
}

public sealed record StorageSummary(
    long TotalAudioBytes,
    long CompletedAudioBytes,
    long ProtectedAudioBytes,
    int CompletedAudioCount,
    int ProtectedAudioCount)
{
    public static StorageSummary Empty { get; } = new(0, 0, 0, 0, 0);
}

public sealed record ConnectionTestResult(
    bool IsSuccess,
    TranscriptionErrorKind? ErrorKind,
    string Message,
    int? LatencyMs = null);

public interface IConnectionTester
{
    Task<ConnectionTestResult> TestConnectionAsync(
        string apiKey,
        string model,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Probes the Gemini model metadata endpoint to verify API key validity, model existence,
/// and network reachability without sending billable audio payloads.
/// </summary>
public sealed class GeminiConnectionTester : IConnectionTester
{
    private readonly IHttpClientAdapter _httpClient;
    private readonly string _baseEndpoint;
    private readonly TimeSpan _timeout;

    public GeminiConnectionTester(
        IHttpClientAdapter httpClient,
        string baseEndpoint = GeminiAudioProvider.DefaultBaseEndpoint,
        TimeSpan? timeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _baseEndpoint = string.IsNullOrWhiteSpace(baseEndpoint)
            ? GeminiAudioProvider.DefaultBaseEndpoint
            : baseEndpoint.Trim();
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Connection tester classifies all transport/HTTP errors into structured ConnectionTestResult.")]
    public async Task<ConnectionTestResult> TestConnectionAsync(
        string apiKey,
        string model,
        CancellationToken cancellationToken = default)
    {
        string trimmedKey = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmedKey))
        {
            return new ConnectionTestResult(
                IsSuccess: false,
                ErrorKind: TranscriptionErrorKind.AuthInvalid,
                Message: "請先輸入 Gemini API Key。");
        }

        string effectiveModel = string.IsNullOrWhiteSpace(model)
            ? GeminiModelPresets.DefaultModel
            : model.Trim();
        string endpointText = $"{_baseEndpoint.TrimEnd('/')}/v1beta/models/{Uri.EscapeDataString(effectiveModel)}";
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out Uri? endpointUri))
        {
            return new ConnectionTestResult(
                IsSuccess: false,
                ErrorKind: TranscriptionErrorKind.Unknown,
                Message: $"無效的 API 端點：{endpointText}");
        }

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["x-goog-api-key"] = trimmedKey,
        };

        var request = new HttpRequestData(
            Endpoint: endpointUri,
            Method: HttpMethod.Get,
            Headers: headers,
            Body: ReadOnlyMemory<byte>.Empty,
            Timeout: _timeout);

        var sw = Stopwatch.StartNew();
        try
        {
            HttpResponseData response = await _httpClient.SendAsync(request, cancellationToken);
            int latencyMs = (int)Math.Max(0, sw.ElapsedMilliseconds);

            if (response.StatusCode is >= 200 and <= 299)
            {
                return new ConnectionTestResult(
                    IsSuccess: true,
                    ErrorKind: null,
                    Message: $"連線成功（模型：{effectiveModel}，延遲 {latencyMs} ms）。",
                    LatencyMs: latencyMs);
            }

            string? bodyText = response.Body.IsEmpty
                ? null
                : Encoding.UTF8.GetString(response.Body.Span);
            TranscriptionException mapped = GeminiAudioProvider.MapHttpStatus(response.StatusCode, bodyText);
            return new ConnectionTestResult(
                IsSuccess: false,
                ErrorKind: mapped.Kind,
                Message: $"{mapped.Kind.GetUserFacingSummary()}（HTTP {response.StatusCode}）",
                LatencyMs: latencyMs);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            TranscriptionException mapped = GeminiAudioProvider.MapTransportError(ex);
            return new ConnectionTestResult(
                IsSuccess: false,
                ErrorKind: mapped.Kind,
                Message: $"{mapped.Kind.GetUserFacingSummary()}（{ex.Message}）");
        }
    }
}

/// <summary>
/// Runtime-reconfigurable Gemini provider wrapper so model/thinking changes take effect immediately.
/// </summary>
public sealed class DynamicGeminiProvider : ITranscriptionProvider
{
    private readonly object _gate = new();
    private readonly IHttpClientAdapter _httpClient;
    private readonly string _baseEndpoint;
    private readonly TimeSpan _timeout;
    private string _model;
    private bool _disableThinking;

    public DynamicGeminiProvider(
        IHttpClientAdapter httpClient,
        string initialModel = GeminiModelPresets.DefaultModel,
        bool disableThinking = true,
        string baseEndpoint = GeminiAudioProvider.DefaultBaseEndpoint,
        TimeSpan? timeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _model = string.IsNullOrWhiteSpace(initialModel) ? GeminiModelPresets.DefaultModel : initialModel.Trim();
        _disableThinking = disableThinking;
        _baseEndpoint = baseEndpoint;
        _timeout = timeout ?? GeminiAudioProvider.DefaultTimeout;
    }

    public string ProviderId => "gemini-flash";

    public string Model
    {
        get
        {
            lock (_gate)
            {
                return _model;
            }
        }
    }

    public bool DisableThinking
    {
        get
        {
            lock (_gate)
            {
                return _disableThinking;
            }
        }
    }

    public void Configure(string model, bool disableThinking)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(model))
            {
                _model = model.Trim();
            }

            _disableThinking = disableThinking;
        }
    }

    public Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        string activeModel;
        bool disableThinking;
        lock (_gate)
        {
            activeModel = _model;
            disableThinking = _disableThinking;
        }

        var inner = new GeminiAudioProvider(
            _httpClient,
            model: activeModel,
            baseEndpoint: _baseEndpoint,
            timeout: _timeout,
            disableThinking: disableThinking);
        return inner.TranscribeAsync(request, cancellationToken);
    }
}

public sealed class FlowmingoAppControllerDependencies
{
    public FlowmingoAppControllerDependencies(
        IRecordingVault vault,
        ITranscriptionProvider provider,
        IWinAudioCaptureEngine audioCapture,
        IWinFocusDetector focusDetector,
        TransientClipboardPaster textInserter,
        IClipboardAdapter clipboard,
        IApiKeyStore apiKeyStore,
        IAppSettingsStore settingsStore,
        IAudioCompressor? audioCompressor = null,
        INetworkMonitor? networkMonitor = null,
        IStartupRegistrationService? startupRegistration = null,
        IConnectionTester? connectionTester = null,
        IClock? clock = null,
        ProactiveRetryPolicy? retryPolicy = null,
        double cancelSaveThresholdSeconds = 2.0)
    {
        Vault = vault ?? throw new ArgumentNullException(nameof(vault));
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        AudioCapture = audioCapture ?? throw new ArgumentNullException(nameof(audioCapture));
        FocusDetector = focusDetector ?? throw new ArgumentNullException(nameof(focusDetector));
        TextInserter = textInserter ?? throw new ArgumentNullException(nameof(textInserter));
        Clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        ApiKeyStore = apiKeyStore ?? throw new ArgumentNullException(nameof(apiKeyStore));
        SettingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        AudioCompressor = audioCompressor;
        NetworkMonitor = networkMonitor;
        StartupRegistration = startupRegistration;
        ConnectionTester = connectionTester;
        Clock = clock ?? new SystemClock();
        RetryPolicy = retryPolicy ?? new ProactiveRetryPolicy();
        CancelSaveThresholdSeconds = cancelSaveThresholdSeconds;
    }

    public IRecordingVault Vault { get; }
    public ITranscriptionProvider Provider { get; }
    public IWinAudioCaptureEngine AudioCapture { get; }
    public IAudioCompressor? AudioCompressor { get; }
    public IWinFocusDetector FocusDetector { get; }
    public TransientClipboardPaster TextInserter { get; }
    public IClipboardAdapter Clipboard { get; }
    public IApiKeyStore ApiKeyStore { get; }
    public IAppSettingsStore SettingsStore { get; }
    public INetworkMonitor? NetworkMonitor { get; }
    public IStartupRegistrationService? StartupRegistration { get; }
    public IConnectionTester? ConnectionTester { get; }
    public IClock Clock { get; }
    public ProactiveRetryPolicy RetryPolicy { get; }
    public double CancelSaveThresholdSeconds { get; }
}

public sealed class HudStateChangedEventArgs(HudState state) : EventArgs
{
    public HudState State { get; } = state;
}

public sealed class CopyPopupEventArgs(NoInputCopyState popup) : EventArgs
{
    public NoInputCopyState Popup { get; } = popup;
}

public sealed class BackgroundRetryEventArgs(BackgroundRetryNotification notification) : EventArgs
{
    public BackgroundRetryNotification Notification { get; } = notification;
}

/// <summary>
/// ViewModel-ready observable controller coordinating Flowmingo.Core with Windows services and WPF UI.
/// </summary>
public sealed class FlowmingoAppController : INotifyPropertyChanged, IDisposable
{
    public const int WaveformBarCount = 24;

    private readonly FlowmingoAppControllerDependencies _deps;
    private readonly DictationCoordinator _coordinator;
    private readonly object _waveformLock = new();
    private readonly float[] _waveformBars = new float[WaveformBarCount];
    private (float RmsDbfs, double TimestampSeconds)? _pendingMeterSample;
    private bool _meterPumpActive;

    private HudState _hudState = HudState.Idle();
    private IReadOnlyList<RecordingRecord> _records = Array.Empty<RecordingRecord>();
    private IReadOnlyList<RecordingRecord> _filteredRecords = Array.Empty<RecordingRecord>();
    private string _searchQuery = string.Empty;
    private HistoryFilter _selectedFilter = HistoryFilter.All;
    private IReadOnlyList<DictionaryEntry> _dictionaryEntries = Array.Empty<DictionaryEntry>();
    private IReadOnlyList<AudioInputDevice> _availableMicrophones = Array.Empty<AudioInputDevice>();
    private string _activeMicName = "系統預設麥克風";
    private bool _isSilentWarningActive;
    private double _recordingElapsedSeconds;
    private double? _recordingStartMonotonicSeconds;
    private bool _isOnline = true;
    private NoInputCopyState? _activeCopyPopup;
    private BackgroundRetryNotification? _lastBackgroundRetryNotification;
    private CrashRecoveryReport? _lastCrashRecoveryReport;
    private string? _crashRecoveryBanner;
    private string? _lastStatusMessage;
    private StorageSummary _storageSummary = StorageSummary.Empty;
    private AppSettings _settings;
    private WinFocusSnapshot? _stopFocusSnapshot;
    private bool _disposed;

    public FlowmingoAppController(FlowmingoAppControllerDependencies dependencies)
    {
        _deps = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
        _settings = _deps.SettingsStore.Load();
        Array.Fill(_waveformBars, 0.06f);

        HotkeyTriggerKey triggerKey = _settings.ResolveHotkeyTriggerKey();
        HookProcessor = new WinHotkeyHookProcessor(triggerKey);

        var coordinatorDeps = new DictationCoordinatorDependencies(
            vault: _deps.Vault,
            provider: _deps.Provider,
            audioCapture: _deps.AudioCapture,
            focusDetector: _deps.FocusDetector,
            textInserter: _deps.TextInserter,
            apiKeyProvider: _deps.ApiKeyStore,
            audioCompressor: _deps.AudioCompressor,
            clock: _deps.Clock,
            retryPolicy: _deps.RetryPolicy,
            cancelSaveThresholdSeconds: _deps.CancelSaveThresholdSeconds,
            recordingAudioFormat: AudioFormat.Wav,
            triggerKey: triggerKey);

        _coordinator = new DictationCoordinator(
            coordinatorDeps,
            onHudStateChanged: HandleCoordinatorHudStateChangedAsync,
            onDeliveryEvent: HandleCoordinatorDeliveryEventAsync);

        _deps.AudioCapture.MeterUpdated += OnAudioCaptureMeterUpdated;
        if (_deps.NetworkMonitor is not null)
        {
            _isOnline = _deps.NetworkMonitor.IsOnline;
            _deps.NetworkMonitor.ConnectivityChanged += OnNetworkConnectivityChanged;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<HudStateChangedEventArgs>? HudStateChanged;
    public event EventHandler<CopyPopupEventArgs>? CopyPopupRequested;
    public event EventHandler<BackgroundRetryEventArgs>? BackgroundRetryNotified;

    public HudState HudState => _hudState;
    public IReadOnlyList<RecordingRecord> Records => _records;
    public IReadOnlyList<RecordingRecord> FilteredRecords => _filteredRecords;
    public string SearchQuery => _searchQuery;
    public HistoryFilter SelectedFilter => _selectedFilter;
    public IReadOnlyList<DictionaryEntry> DictionaryEntries => _dictionaryEntries;
    public IReadOnlyList<AudioInputDevice> AvailableMicrophones => _availableMicrophones;
    public string ActiveMicName => _activeMicName;
    public bool IsSilentWarningActive => _isSilentWarningActive;

    public IReadOnlyList<float> WaveformLevels
    {
        get
        {
            lock (_waveformLock)
            {
                return _waveformBars.ToArray();
            }
        }
    }

    public double RecordingElapsedSeconds => _recordingElapsedSeconds;
    public bool IsOnline => _isOnline;
    public NoInputCopyState? ActiveCopyPopup => _activeCopyPopup;
    public BackgroundRetryNotification? LastBackgroundRetryNotification => _lastBackgroundRetryNotification;
    public CrashRecoveryReport? LastCrashRecoveryReport => _lastCrashRecoveryReport;
    public string? CrashRecoveryBanner => _crashRecoveryBanner;
    public string? LastStatusMessage => _lastStatusMessage;
    public StorageSummary StorageSummary => _storageSummary;
    public AppSettings Settings => _settings;
    public WinHotkeyHookProcessor HookProcessor { get; }

    public int PendingRetryCount => _records.Count(r =>
        r.Status is RecordingStatus.RetryingScheduled or RecordingStatus.FailedActionRequired);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _settings = _deps.SettingsStore.Load();
        ApplySettingsInMemory(_settings);
        RefreshMicrophones();

        CrashRecoveryReport report = await _coordinator.BootstrapAsync(cancellationToken);
        _lastCrashRecoveryReport = report;
        OnPropertyChanged(nameof(LastCrashRecoveryReport));

        int rescuedTotal = report.RescuedRecordingIds.Count + report.OrphanRecordingIds.Count;
        if (rescuedTotal > 0)
        {
            _crashRecoveryBanner = $"啟動修復已自動救回 {rescuedTotal} 筆未完成錄音，已排程背景補送轉錄。";
            OnPropertyChanged(nameof(CrashRecoveryBanner));
        }

        _deps.NetworkMonitor?.StartMonitoring();
        await RefreshRecordsAsync(cancellationToken);
        await RefreshDictionaryAsync(cancellationToken);
    }

    public async Task<WinHotkeyHookDecision> HandleHookEventAsync(
        WinKeyboardHookEvent hookEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hookEvent);

        WinHotkeyHookDecision decision = HookProcessor.Process(hookEvent);
        switch (decision.Action)
        {
            case HotkeyAction.StartPreRoll:
                await _deps.AudioCapture.StartPreRollAsync(cancellationToken);
                break;
            case HotkeyAction.DiscardPreRoll:
                await _deps.AudioCapture.DiscardPreRollAsync(cancellationToken);
                break;
            case HotkeyAction.StartRecording:
                _ = await StartRecordingAsync(cancellationToken);
                break;
            case HotkeyAction.StopRecording:
                _ = await StopRecordingAndTranscribeAsync(cancellationToken);
                break;
            case HotkeyAction.CancelRecording:
                await CancelRecordingAsync(cancellationToken);
                break;
        }

        return decision;
    }

    public async Task<RecordingRecord> StartRecordingAsync(CancellationToken cancellationToken = default)
    {
        ResetWaveform();
        _recordingStartMonotonicSeconds = _deps.Clock.MonotonicSeconds;
        _recordingElapsedSeconds = 0;
        OnPropertyChanged(nameof(RecordingElapsedSeconds));

        try
        {
            RecordingRecord started = await _coordinator.StartRecordingAsync(cancellationToken);
            HookProcessor.SyncMode(HotkeySessionMode.Recording);
            if (!string.IsNullOrWhiteSpace(started.MicDeviceName))
            {
                _activeMicName = started.MicDeviceName;
                OnPropertyChanged(nameof(ActiveMicName));
            }

            await RefreshRecordsAsync(cancellationToken);
            return started;
        }
        catch
        {
            HookProcessor.SyncMode(HotkeySessionMode.Idle);
            _recordingStartMonotonicSeconds = null;
            throw;
        }
    }

    public async Task<RecordingRecord> StopRecordingAndTranscribeAsync(CancellationToken cancellationToken = default)
    {
        _stopFocusSnapshot = await _deps.FocusDetector.GetFocusSnapshotAsync(cancellationToken);
        HookProcessor.SyncMode(HotkeySessionMode.Idle);
        _recordingStartMonotonicSeconds = null;

        RecordingRecord result = await _coordinator.StopRecordingAndTranscribeAsync(cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        return result;
    }

    public async Task CancelRecordingAsync(CancellationToken cancellationToken = default)
    {
        HookProcessor.SyncMode(HotkeySessionMode.Idle);
        _recordingStartMonotonicSeconds = null;
        await _coordinator.CancelRecordingAsync(cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
    }

    public async Task ToggleRecordingAsync(CancellationToken cancellationToken = default)
    {
        if (_hudState.Kind == HudStateKind.Recording)
        {
            _ = await StopRecordingAndTranscribeAsync(cancellationToken);
        }
        else
        {
            _ = await StartRecordingAsync(cancellationToken);
        }
    }

    public async Task IngestAudioMeterAsync(
        float rmsDbfs,
        double timestampSeconds,
        CancellationToken cancellationToken = default)
    {
        AudioMeterSnapshot snapshot = await _coordinator.IngestAudioDbfsAsync(rmsDbfs, timestampSeconds, cancellationToken);
        PushWaveformBar(Math.Max(0.06f, snapshot.NormalizedLevel));

        if (_recordingStartMonotonicSeconds.HasValue)
        {
            _recordingElapsedSeconds = Math.Max(0.0, _deps.Clock.MonotonicSeconds - _recordingStartMonotonicSeconds.Value);
            OnPropertyChanged(nameof(RecordingElapsedSeconds));
        }

        if (_isSilentWarningActive != snapshot.SilentInputWarning)
        {
            _isSilentWarningActive = snapshot.SilentInputWarning;
            OnPropertyChanged(nameof(IsSilentWarningActive));
        }
    }

    public async Task<string> SwitchMicrophoneAsync(
        string? deviceId,
        CancellationToken cancellationToken = default)
    {
        string? normalized = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        AppSettings updated = _settings with { PreferredMicrophoneId = normalized };
        _settings = updated;
        _deps.SettingsStore.Save(updated);
        OnPropertyChanged(nameof(Settings));

        string newMicName;
        if (_hudState.Kind == HudStateKind.Recording)
        {
            newMicName = await _deps.AudioCapture.SwitchActiveMicrophoneAsync(normalized, cancellationToken);
            await _coordinator.ResetSilentWatchdogAsync(newMicName, cancellationToken);
            _isSilentWarningActive = false;
            OnPropertyChanged(nameof(IsSilentWarningActive));
        }
        else
        {
            _deps.AudioCapture.SelectMicrophone(normalized);
            RefreshMicrophones();
            newMicName = _activeMicName;
        }

        _activeMicName = newMicName;
        OnPropertyChanged(nameof(ActiveMicName));
        SetStatusMessage($"已切換麥克風：{newMicName}");
        return newMicName;
    }

    public async Task<RecordingRecord> TranscribeRecordingAsync(
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        RecordingRecord result = await _coordinator.TranscribeExistingAsync(recordId, cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        return result;
    }

    public async Task<RecordingRecord> RetryRecordingAsync(
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        RecordingRecord result = await _coordinator.RetryRecordingAsync(recordId, cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<RecordingRecord>> ProcessDueRetriesAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RecordingRecord> results = await _coordinator.ProcessDueRetriesAsync(cancellationToken);
        if (results.Count > 0)
        {
            await RefreshRecordsAsync(cancellationToken);
        }

        return results;
    }

    public async Task RefreshRecordsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RecordingRecord> fetched = await _deps.Vault.GetRecordingsAsync(
            status: null,
            searchQuery: null,
            limit: null,
            cancellationToken: cancellationToken);

        _records = fetched;
        _storageSummary = ComputeStorageSummary(fetched);
        RecomputeFilteredRecords();
        OnPropertyChanged(nameof(Records));
        OnPropertyChanged(nameof(StorageSummary));
        OnPropertyChanged(nameof(PendingRetryCount));
    }

    public async Task RefreshDictionaryAsync(CancellationToken cancellationToken = default)
    {
        _dictionaryEntries = await _deps.Vault.GetDictionaryEntriesAsync(
            enabledOnly: false,
            cancellationToken: cancellationToken);
        OnPropertyChanged(nameof(DictionaryEntries));
    }

    public void RefreshMicrophones()
    {
        _availableMicrophones = _deps.AudioCapture.GetAvailableMicrophones();
        OnPropertyChanged(nameof(AvailableMicrophones));

        string? preferredId = _settings.PreferredMicrophoneId;
        AudioInputDevice? selected = null;
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            selected = _availableMicrophones.FirstOrDefault(m =>
                string.Equals(m.Id, preferredId, StringComparison.OrdinalIgnoreCase));
        }

        selected ??= _availableMicrophones.FirstOrDefault(m => m.IsDefault)
            ?? (_availableMicrophones.Count > 0 ? _availableMicrophones[0] : null);

        _activeMicName = selected?.Name ?? "系統預設麥克風";
        OnPropertyChanged(nameof(ActiveMicName));
    }

    public void SetSearchQuery(string? query)
    {
        string normalized = query ?? string.Empty;
        if (string.Equals(_searchQuery, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _searchQuery = normalized;
        OnPropertyChanged(nameof(SearchQuery));
        RecomputeFilteredRecords();
    }

    public void SetHistoryFilter(HistoryFilter filter)
    {
        if (_selectedFilter == filter)
        {
            return;
        }

        _selectedFilter = filter;
        OnPropertyChanged(nameof(SelectedFilter));
        RecomputeFilteredRecords();
    }

    public async Task DeleteAudioOnlyAsync(Guid recordId, CancellationToken cancellationToken = default)
    {
        await _deps.Vault.DeleteAudioOnlyAsync(recordId, cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        SetStatusMessage("已刪除本機音檔（文字紀錄完整保留）。");
    }

    public async Task DeleteRecordAsync(Guid recordId, CancellationToken cancellationToken = default)
    {
        await _deps.Vault.DeleteRecordAsync(recordId, cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        SetStatusMessage("已刪除紀錄與對應音檔。");
    }

    public async Task<int> DeleteRecordsBatchAsync(
        IEnumerable<Guid> recordIds,
        AudioDeletionMode mode = AudioDeletionMode.DeleteRecordAndAudio,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        int deleted = await _deps.Vault.DeleteRecordsAsync(recordIds, mode, cancellationToken);
        await RefreshRecordsAsync(cancellationToken);
        SetStatusMessage(mode == AudioDeletionMode.DeleteAudioOnly
            ? $"已清理 {deleted} 筆音檔（文字紀錄保留）。"
            : $"已批次刪除 {deleted} 筆紀錄與音檔。");
        return deleted;
    }

    public async Task<int> CleanCompletedAudioOnlyAsync(CancellationToken cancellationToken = default)
    {
        Guid[] completedWithAudio = _records
            .Where(r => r.Status == RecordingStatus.Completed && !string.IsNullOrWhiteSpace(r.AudioRelativePath))
            .Select(r => r.Id)
            .ToArray();

        if (completedWithAudio.Length == 0)
        {
            return 0;
        }

        return await DeleteRecordsBatchAsync(completedWithAudio, AudioDeletionMode.DeleteAudioOnly, cancellationToken);
    }

    public async Task SaveDictionaryEntryAsync(DictionaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        DictionaryEntry updated = entry with { UpdatedAt = _deps.Clock.UtcNow };
        await _deps.Vault.UpsertDictionaryEntryAsync(updated, cancellationToken);
        await RefreshDictionaryAsync(cancellationToken);
    }

    public async Task DeleteDictionaryEntryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _deps.Vault.DeleteDictionaryEntryAsync(id, cancellationToken);
        await RefreshDictionaryAsync(cancellationToken);
    }

    public Task<string> ExportDictionaryJsonAsync(CancellationToken cancellationToken = default) =>
        _deps.Vault.ExportDictionaryJsonAsync(cancellationToken);

    public async Task<int> ImportDictionaryJsonAsync(string json, CancellationToken cancellationToken = default)
    {
        int count = await _deps.Vault.ImportDictionaryJsonAsync(json, cancellationToken);
        await RefreshDictionaryAsync(cancellationToken);
        return count;
    }

    public Task UpdateSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        _settings = settings;
        _deps.SettingsStore.Save(settings);
        ApplySettingsInMemory(settings);
        _deps.StartupRegistration?.SetEnabled(settings.LaunchAtStartup);
        OnPropertyChanged(nameof(Settings));
        SetStatusMessage("設定已儲存並立即生效。");
        return Task.CompletedTask;
    }

    public async Task SaveApiKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        await _deps.ApiKeyStore.SaveApiKeyAsync(apiKey, cancellationToken);
        SetStatusMessage(string.IsNullOrWhiteSpace(apiKey) ? "已清除 API Key。" : "已安全加密儲存 Gemini API Key。");
    }

    public Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) =>
        _deps.ApiKeyStore.GetApiKeyAsync(cancellationToken);

    public async Task<ConnectionTestResult> TestConnectionAsync(
        string? apiKeyOverride = null,
        string? modelOverride = null,
        CancellationToken cancellationToken = default)
    {
        string effectiveKey = !string.IsNullOrWhiteSpace(apiKeyOverride)
            ? apiKeyOverride.Trim()
            : (await _deps.ApiKeyStore.GetApiKeyAsync(cancellationToken) ?? string.Empty);

        string effectiveModel = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : _settings.Model;

        if (_deps.ConnectionTester is null)
        {
            return new ConnectionTestResult(
                IsSuccess: false,
                ErrorKind: TranscriptionErrorKind.Unknown,
                Message: "未設定連線測試服務。");
        }

        return await _deps.ConnectionTester.TestConnectionAsync(effectiveKey, effectiveModel, cancellationToken);
    }

    public async Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
    {
        await _deps.Clipboard.SetTextAsync(text ?? string.Empty, cancellationToken);
        SetStatusMessage("已複製文字至剪貼簿。");
    }

    public string? GetAudioFilePath(RecordingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.AudioRelativePath))
        {
            return null;
        }

        return _deps.Vault.GetAudioFilePath(record.AudioRelativePath);
    }

    public void DismissCopyPopup()
    {
        _activeCopyPopup = null;
        OnPropertyChanged(nameof(ActiveCopyPopup));
    }

    public void DismissHud()
    {
        if (_hudState.Kind == HudStateKind.Recording)
        {
            return;
        }

        _hudState = HudState.Idle();
        OnPropertyChanged(nameof(HudState));
        HudStateChanged?.Invoke(this, new HudStateChangedEventArgs(_hudState));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _deps.AudioCapture.MeterUpdated -= OnAudioCaptureMeterUpdated;
        if (_deps.NetworkMonitor is not null)
        {
            _deps.NetworkMonitor.ConnectivityChanged -= OnNetworkConnectivityChanged;
            _deps.NetworkMonitor.StopMonitoring();
        }

        _coordinator.Dispose();
    }

    private void ApplySettingsInMemory(AppSettings settings)
    {
        HotkeyTriggerKey triggerKey = settings.ResolveHotkeyTriggerKey();
        HookProcessor.SetTriggerKey(triggerKey);
        _coordinator.SetTriggerKey(triggerKey);
        _deps.TextInserter.RestoreClipboard = settings.RestoreClipboardAfterPaste;
        _deps.AudioCapture.SelectMicrophone(settings.PreferredMicrophoneId);

        if (_deps.Provider is DynamicGeminiProvider dynamicProvider)
        {
            dynamicProvider.Configure(settings.Model, settings.DisableThinking);
        }
    }

    private Task HandleCoordinatorHudStateChangedAsync(HudState state)
    {
        _hudState = state;
        if (state.Kind == HudStateKind.Recording)
        {
            _isSilentWarningActive = state.SilentInputWarning;
            if (!string.IsNullOrWhiteSpace(state.MicDeviceName))
            {
                _activeMicName = state.MicDeviceName;
                OnPropertyChanged(nameof(ActiveMicName));
            }
        }
        else
        {
            _isSilentWarningActive = false;
        }

        OnPropertyChanged(nameof(HudState));
        OnPropertyChanged(nameof(IsSilentWarningActive));
        HudStateChanged?.Invoke(this, new HudStateChangedEventArgs(state));
        return Task.CompletedTask;
    }

    private async Task HandleCoordinatorDeliveryEventAsync(DeliveryEvent deliveryEvent)
    {
        switch (deliveryEvent.Kind)
        {
            case DeliveryEventKind.Paste:
                SetStatusMessage("已自動貼上潤飾後文字。");
                break;

            case DeliveryEventKind.ShowCopyPopup when deliveryEvent.Record is not null:
                WinFocusSnapshot currentFocus = await _deps.FocusDetector.GetFocusSnapshotAsync();
                CopyPopupReason reason = SmartDeliveryRouter.EvaluatePasteBlockReason(_stopFocusSnapshot, currentFocus)
                    ?? CopyPopupReason.PasteFailed;
                NoInputCopyState popup = SmartDeliveryRouter.CreateCopyPopupState(deliveryEvent.Record, reason);
                _activeCopyPopup = popup;
                OnPropertyChanged(nameof(ActiveCopyPopup));
                CopyPopupRequested?.Invoke(this, new CopyPopupEventArgs(popup));
                break;

            case DeliveryEventKind.BackgroundRetryCompleted when deliveryEvent.Record is not null:
                BackgroundRetryNotification notification = SmartDeliveryRouter.CreateBackgroundNotification(deliveryEvent.Record);
                _lastBackgroundRetryNotification = notification;
                OnPropertyChanged(nameof(LastBackgroundRetryNotification));
                BackgroundRetryNotified?.Invoke(this, new BackgroundRetryEventArgs(notification));
                break;

            case DeliveryEventKind.CancelledDiscarded:
                SetStatusMessage("錄音未滿 2 秒，已直接取消。");
                break;

            case DeliveryEventKind.CancelledSaved:
                SetStatusMessage("已取消錄音並保留音檔於歷史紀錄，可隨時轉成文字。");
                break;

            case DeliveryEventKind.TranscriptionScheduledForRetry:
                SetStatusMessage(deliveryEvent.ErrorKind?.GetUserFacingSummary() ?? "已排程自動重試。");
                break;

            case DeliveryEventKind.TranscriptionActionRequired:
                SetStatusMessage(deliveryEvent.ErrorKind?.GetUserFacingSummary() ?? "轉錄需要手動處理。");
                break;
        }
    }

    public void ClearCrashRecoveryBanner()
    {
        if (_crashRecoveryBanner is not null)
        {
            _crashRecoveryBanner = null;
            OnPropertyChanged(nameof(CrashRecoveryBanner));
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Event handler for background audio metering must never crash audio thread.")]
    private void OnAudioCaptureMeterUpdated(object? sender, AudioMeterEventArgs e)
    {
        if (_disposed || _hudState.Kind != HudStateKind.Recording)
        {
            return;
        }

        bool shouldStartPump;
        lock (_waveformLock)
        {
            _pendingMeterSample = (e.RmsDbfs, e.TimestampSeconds);
            shouldStartPump = !_meterPumpActive;
            if (shouldStartPump)
            {
                _meterPumpActive = true;
            }
        }

        if (shouldStartPump)
        {
            _ = Task.Run(DrainMeterPumpAsync);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Meter pump isolates transient metering errors during teardown.")]
    private async Task DrainMeterPumpAsync()
    {
        while (true)
        {
            (float RmsDbfs, double TimestampSeconds) sample;
            lock (_waveformLock)
            {
                if (_disposed || _hudState.Kind != HudStateKind.Recording || !_pendingMeterSample.HasValue)
                {
                    _pendingMeterSample = null;
                    _meterPumpActive = false;
                    return;
                }

                sample = _pendingMeterSample.Value;
                _pendingMeterSample = null;
            }

            try
            {
                await IngestAudioMeterAsync(sample.RmsDbfs, sample.TimestampSeconds);
            }
            catch (Exception)
            {
                // Ignore transient metering errors during teardown.
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Background network event callback must safely handle connectivity transitions.")]
    private void OnNetworkConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        _isOnline = e.Connectivity == NetworkConnectivity.Online;
        OnPropertyChanged(nameof(IsOnline));

        if (_disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                IReadOnlyList<RecordingRecord> retried = await _coordinator.HandleConnectivityChangeAsync(e.Connectivity);
                if (retried.Count > 0)
                {
                    await RefreshRecordsAsync();
                }
            }
            catch (Exception)
            {
                // Retries remain safely durable in SQLite vault.
            }
        });
    }

    private void RecomputeFilteredRecords()
    {
        string trimmedQuery = _searchQuery.Trim();
        List<RecordingRecord> result = [];

        foreach (RecordingRecord record in _records)
        {
            if (!MatchesFilter(record, _selectedFilter))
            {
                continue;
            }

            if (trimmedQuery.Length > 0)
            {
                bool matches = (record.PolishedText?.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (record.RawTranscript?.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (record.ErrorMessage?.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!matches)
                {
                    continue;
                }
            }

            result.Add(record);
        }

        _filteredRecords = result;
        OnPropertyChanged(nameof(FilteredRecords));
    }

    private static bool MatchesFilter(RecordingRecord record, HistoryFilter filter) => filter switch
    {
        HistoryFilter.All => true,
        HistoryFilter.PendingRetry => record.Status
            is RecordingStatus.RetryingScheduled
            or RecordingStatus.FailedActionRequired
            or RecordingStatus.RecordedPending
            or RecordingStatus.Transcribing,
        HistoryFilter.Cancelled => record.Status == RecordingStatus.CancelledSaved,
        HistoryFilter.Completed => record.Status == RecordingStatus.Completed,
        _ => true,
    };

    private static StorageSummary ComputeStorageSummary(IReadOnlyList<RecordingRecord> records)
    {
        long totalBytes = 0;
        long completedBytes = 0;
        long protectedBytes = 0;
        int completedCount = 0;
        int protectedCount = 0;

        foreach (RecordingRecord record in records)
        {
            if (string.IsNullOrWhiteSpace(record.AudioRelativePath))
            {
                continue;
            }

            long size = Math.Max(0, record.AudioSizeBytes);
            totalBytes += size;
            if (record.Status == RecordingStatus.Completed)
            {
                completedBytes += size;
                completedCount++;
            }
            else
            {
                protectedBytes += size;
                protectedCount++;
            }
        }

        return new StorageSummary(totalBytes, completedBytes, protectedBytes, completedCount, protectedCount);
    }

    private void PushWaveformBar(float level)
    {
        lock (_waveformLock)
        {
            Array.Copy(_waveformBars, 1, _waveformBars, 0, WaveformBarCount - 1);
            _waveformBars[WaveformBarCount - 1] = Math.Clamp(level, 0.06f, 1.0f);
        }

        OnPropertyChanged(nameof(WaveformLevels));
    }

    private void ResetWaveform()
    {
        lock (_waveformLock)
        {
            Array.Fill(_waveformBars, 0.06f);
        }

        OnPropertyChanged(nameof(WaveformLevels));
    }

    private void SetStatusMessage(string message)
    {
        _lastStatusMessage = message;
        OnPropertyChanged(nameof(LastStatusMessage));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
