package com.flowmingo.android

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import androidx.core.content.ContextCompat
import com.flowmingo.android.audio.AndroidAudioCaptureEngine
import com.flowmingo.android.audio.AndroidAudioCompressor
import com.flowmingo.android.audio.AudioInputDevice
import com.flowmingo.android.audio.AudioPlaybackManager
import com.flowmingo.android.data.AndroidSQLiteRecordingVault
import com.flowmingo.android.data.AppPreferences
import com.flowmingo.android.data.DynamicGeminiProvider
import com.flowmingo.android.data.KeystoreApiKeyStore
import com.flowmingo.android.data.KeystoreGistTokenStore
import com.flowmingo.android.data.OkHttpClientAdapter
import com.flowmingo.android.ime.ImeBridge
import com.flowmingo.android.ime.WaveformView
import com.flowmingo.android.service.FlowmingoRecordingService
import com.flowmingo.android.service.FlowmingoRetryWorker
import com.flowmingo.android.service.NetworkConnectivityMonitor
import com.flowmingo.core.coordinator.DictationCoordinator
import com.flowmingo.core.coordinator.DictationCoordinatorDependencies
import com.flowmingo.core.model.DeliveryEvent
import com.flowmingo.core.model.HUDState
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.sync.DictionarySyncOutcome
import com.flowmingo.core.sync.DictionarySyncSettingsStore
import com.flowmingo.core.sync.GistTokenProvider
import com.flowmingo.core.sync.GitHubGistDictionarySyncEngine
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.File
import java.time.Duration
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.concurrent.atomic.AtomicBoolean

public data class DictionarySyncUiStatus(
    val isSyncing: Boolean = false,
    val hasToken: Boolean = false,
    val gistId: String = "",
    val autoSyncEnabled: Boolean = true,
    val lastSyncedAt: Instant? = null,
    val statusMessage: String? = null,
    val succeeded: Boolean? = null,
)

/**
 * Application-wide singleton dependency graph shared across [com.flowmingo.android.ui.MainActivity],
 * [com.flowmingo.android.ime.FlowmingoInputMethodService], [FlowmingoRecordingService],
 * and [FlowmingoRetryWorker].
 */
public class FlowmingoAppContainer(
    context: Context,
    vaultOverride: AndroidSQLiteRecordingVault? = null,
    gistHttpClientOverride: HttpClientAdapter? = null,
    gistTokenProviderOverride: GistTokenProvider? = null,
    dictionarySyncSettingsOverride: DictionarySyncSettingsStore? = null,
    private val onlineStateOverride: (() -> Boolean)? = null,
    private val autoStartSyncOnBootstrap: Boolean = true,
) {
    public val appContext: Context = context.applicationContext
    public val appScope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    public val preferences: AppPreferences = AppPreferences(appContext)
    public val apiKeyStore: KeystoreApiKeyStore = KeystoreApiKeyStore(appContext)
    public val gistTokenStore: KeystoreGistTokenStore = KeystoreGistTokenStore(appContext)
    public val dictionarySyncSettings: DictionarySyncSettingsStore =
        dictionarySyncSettingsOverride ?: gistTokenStore
    public val httpClient: OkHttpClientAdapter = OkHttpClientAdapter()
    public val provider: DynamicGeminiProvider =
        DynamicGeminiProvider(
            modelProvider = { preferences.selectedModel },
            httpClient = httpClient,
        )

    public val vault: AndroidSQLiteRecordingVault =
        vaultOverride
            ?: AndroidSQLiteRecordingVault(
                context = appContext,
                databaseFile = File(appContext.filesDir, "vault/flowmingo.sqlite"),
                recordingsDirectory = File(appContext.filesDir, "recordings"),
            )

    public val dictionarySyncEngine: GitHubGistDictionarySyncEngine =
        GitHubGistDictionarySyncEngine(
            vault = vault,
            httpClient = gistHttpClientOverride ?: httpClient,
            tokenProvider = gistTokenProviderOverride ?: gistTokenStore,
            settingsStore = dictionarySyncSettings,
        )

    public val audioCapture: AndroidAudioCaptureEngine =
        AndroidAudioCaptureEngine(
            context = appContext,
            preferredDeviceIdProvider = { preferences.selectedAudioInputDeviceId },
            onPreferredDeviceChanged = { preferences.selectedAudioInputDeviceId = it },
            onCaptureStopped = {
                FlowmingoRecordingService.stopRecordingForeground(appContext)
            },
        )

    public val audioCompressor: AndroidAudioCompressor = AndroidAudioCompressor()
    public val playbackManager: AudioPlaybackManager = AudioPlaybackManager()
    public val imeBridge: ImeBridge = ImeBridge()

    private val mutableHudState: MutableStateFlow<HUDState> = MutableStateFlow(HUDState.Idle)
    public val hudState: StateFlow<HUDState> = mutableHudState.asStateFlow()

    private val mutableWaveformBars: MutableStateFlow<List<Float>> =
        MutableStateFlow(List(WaveformView.BAR_COUNT) { 0.08f })
    public val waveformBars: StateFlow<List<Float>> = mutableWaveformBars.asStateFlow()

    private val mutableElapsedSeconds: MutableStateFlow<Int> = MutableStateFlow(0)
    public val elapsedRecordingSeconds: StateFlow<Int> = mutableElapsedSeconds.asStateFlow()

    private val mutableActiveMicName: MutableStateFlow<String> =
        MutableStateFlow(audioCapture.resolvePreferredDeviceName())
    public val activeMicName: StateFlow<String> = mutableActiveMicName.asStateFlow()

    private val mutableCopyPopupRecord: MutableStateFlow<RecordingRecord?> = MutableStateFlow(null)
    public val copyPopupRecord: StateFlow<RecordingRecord?> = mutableCopyPopupRecord.asStateFlow()

    private val mutableStatusMessage: MutableStateFlow<String?> = MutableStateFlow(null)
    public val statusMessage: StateFlow<String?> = mutableStatusMessage.asStateFlow()

    private val mutableRecordingsRevision: MutableStateFlow<Long> = MutableStateFlow(0L)
    public val recordingsRevision: StateFlow<Long> = mutableRecordingsRevision.asStateFlow()

    private val mutableDictionaryRevision: MutableStateFlow<Long> = MutableStateFlow(0L)
    public val dictionaryRevision: StateFlow<Long> = mutableDictionaryRevision.asStateFlow()

    private val mutableDictionarySyncStatus: MutableStateFlow<DictionarySyncUiStatus> =
        MutableStateFlow(
            DictionarySyncUiStatus(
                hasToken = gistTokenProviderOverride != null || gistTokenStore.hasToken(),
                gistId = dictionarySyncSettings.gistId.orEmpty(),
                autoSyncEnabled = dictionarySyncSettings.gistAutoSyncEnabled,
                lastSyncedAt = dictionarySyncSettings.gistLastSyncedAt,
            ),
        )
    public val dictionarySyncStatus: StateFlow<DictionarySyncUiStatus> =
        mutableDictionarySyncStatus.asStateFlow()

    private val bootstrapDeferred: CompletableDeferred<Unit> = CompletableDeferred()
    private val started: AtomicBoolean = AtomicBoolean(false)
    private var recordingTimerJob: Job? = null

    @Volatile
    private var mainActivityResumed: Boolean = false

    public fun setMainActivityResumed(resumed: Boolean) {
        mainActivityResumed = resumed
    }

    public fun reportStatusMessage(message: String) {
        mutableStatusMessage.value = message
    }

    public val coordinator: DictationCoordinator =
        DictationCoordinator(
            dependencies =
                DictationCoordinatorDependencies(
                    vault = vault,
                    provider = provider,
                    audioCapture = audioCapture,
                    audioCompressor = audioCompressor,
                    focusDetector = imeBridge,
                    textInserter = imeBridge,
                    apiKeyProvider = apiKeyStore,
                ),
            onHudStateChange = { state ->
                mutableHudState.value = state
                if (state is HUDState.Recording) {
                    state.micDeviceName?.let { mutableActiveMicName.value = it }
                }
            },
            onDeliveryEvent = { event ->
                handleDeliveryEvent(event)
            },
        )

    public val networkMonitor: NetworkConnectivityMonitor =
        NetworkConnectivityMonitor(
            context = appContext,
            coordinator = coordinator,
            scope = appScope,
            onRetryCompleted = { notifyRecordingsChanged() },
        )

    public fun start() {
        if (!started.compareAndSet(false, true)) {
            return
        }
        FlowmingoRecordingService.ensureNotificationChannels(appContext)
        networkMonitor.start()
        observeAudioLevels()
        startDueRetryScheduler()
        startDictionarySyncScheduler()

        appScope.launch {
            try {
                val report = coordinator.bootstrap()
                if (report.rescuedRecordingIds.isNotEmpty() || report.orphanRecordingIds.isNotEmpty()) {
                    notifyRecordingsChanged()
                    FlowmingoRetryWorker.schedule(appContext, delaySeconds = 1L)
                }
                if (currentIsOnline()) {
                    coordinator.processDueRetries()
                    notifyRecordingsChanged()
                }
            } finally {
                bootstrapDeferred.complete(Unit)
            }
            if (autoStartSyncOnBootstrap) {
                appScope.launch {
                    runScheduledDictionarySyncTick()
                }
            }
        }
    }

    public suspend fun awaitBootstrap() {
        bootstrapDeferred.await()
    }

    public fun hasRecordAudioPermission(): Boolean =
        ContextCompat.checkSelfPermission(appContext, Manifest.permission.RECORD_AUDIO) ==
            PackageManager.PERMISSION_GRANTED

    public suspend fun toggleRecording() {
        awaitBootstrap()
        if (coordinator.hudState is HUDState.Recording) {
            stopRecordingAndTranscribe()
        } else {
            startRecording()
        }
    }

    public suspend fun startRecording(): Boolean {
        awaitBootstrap()
        if (!hasRecordAudioPermission()) {
            mutableStatusMessage.value = "需要麥克風權限才能錄音，請在設定頁授權。"
            return false
        }
        playbackManager.stop()
        resetWaveform()
        val micLabel = audioCapture.resolvePreferredDeviceName()
        mutableActiveMicName.value = micLabel
        FlowmingoRecordingService.startRecordingForeground(appContext, micLabel)
        return try {
            val startedRecord = coordinator.startRecording()
            startedRecord.micDeviceName?.let { mutableActiveMicName.value = it }
            startRecordingTimer()
            notifyRecordingsChanged()
            true
        } catch (t: Throwable) {
            FlowmingoRecordingService.stopRecordingForeground(appContext)
            stopRecordingTimer()
            mutableStatusMessage.value = "無法啟動錄音：${t.message ?: "請檢查麥克風權限"}"
            false
        }
    }

    public suspend fun stopRecordingAndTranscribe() {
        awaitBootstrap()
        stopRecordingTimer()
        resetWaveform()
        try {
            coordinator.stopRecordingAndTranscribe()
        } catch (t: Throwable) {
            mutableStatusMessage.value = "停止錄音失敗：${t.message ?: "未知錯誤"}"
        } finally {
            FlowmingoRecordingService.stopRecordingForeground(appContext)
        }
        notifyRecordingsChanged()
    }

    public suspend fun cancelRecording() {
        awaitBootstrap()
        stopRecordingTimer()
        resetWaveform()
        try {
            coordinator.cancelRecording()
        } catch (t: Throwable) {
            mutableStatusMessage.value = "取消錄音失敗：${t.message ?: "未知錯誤"}"
        } finally {
            FlowmingoRecordingService.stopRecordingForeground(appContext)
        }
        notifyRecordingsChanged()
    }

    public suspend fun retryRecording(id: String) {
        awaitBootstrap()
        runCatching {
            coordinator.retryRecording(id)
        }.onFailure { t ->
            mutableStatusMessage.value = "重試失敗：${t.message ?: "未知錯誤"}"
        }
        notifyRecordingsChanged()
    }

    public suspend fun transcribeCancelled(id: String) {
        awaitBootstrap()
        runCatching {
            coordinator.transcribeCancelled(id)
        }.onFailure { t ->
            mutableStatusMessage.value = "轉錄失敗：${t.message ?: "未知錯誤"}"
        }
        notifyRecordingsChanged()
    }

    public fun listInputDevices(): List<AudioInputDevice> = audioCapture.listInputDevices()

    public suspend fun switchAudioInputDevice(deviceId: Int?): String {
        val micName = audioCapture.switchActiveInputDevice(deviceId)
        mutableActiveMicName.value = micName
        coordinator.resetSilentWatchdog(micName)
        mutableStatusMessage.value = "已切換麥克風：$micName"
        return micName
    }

    public suspend fun cycleNextAudioInputDevice(): String {
        val devices = audioCapture.listInputDevices()
        if (devices.isEmpty()) {
            return switchAudioInputDevice(null)
        }
        val currentId = preferences.selectedAudioInputDeviceId
        val nextId =
            when {
                currentId == null -> devices.first().id
                else -> {
                    val idx = devices.indexOfFirst { it.id == currentId }
                    if (idx < 0 || idx + 1 >= devices.size) null else devices[idx + 1].id
                }
            }
        return switchAudioInputDevice(nextId)
    }

    public fun dismissCopyPopup() {
        mutableCopyPopupRecord.value = null
    }

    public fun clearStatusMessage() {
        mutableStatusMessage.value = null
    }

    public fun notifyRecordingsChanged() {
        mutableRecordingsRevision.value = mutableRecordingsRevision.value + 1L
    }

    public fun notifyDictionaryChanged() {
        mutableDictionaryRevision.value = mutableDictionaryRevision.value + 1L
    }

    public fun refreshDictionarySyncMetadata(
        hasTokenOverride: Boolean? = null,
        statusMessage: String? = mutableDictionarySyncStatus.value.statusMessage,
        succeeded: Boolean? = mutableDictionarySyncStatus.value.succeeded,
    ) {
        mutableDictionarySyncStatus.update { current ->
            current.copy(
                hasToken = hasTokenOverride ?: current.hasToken,
                gistId = dictionarySyncSettings.gistId.orEmpty(),
                autoSyncEnabled = dictionarySyncSettings.gistAutoSyncEnabled,
                lastSyncedAt = dictionarySyncSettings.gistLastSyncedAt,
                statusMessage = statusMessage,
                succeeded = succeeded,
            )
        }
    }

    public fun updateGistId(newGistId: String) {
        val cleaned = newGistId.trim().takeIf { it.isNotEmpty() }
        val changed = dictionarySyncSettings.gistId != cleaned
        dictionarySyncSettings.gistId = cleaned
        if (changed) {
            dictionarySyncSettings.gistLastETag = null
        }
        refreshDictionarySyncMetadata(
            statusMessage = if (cleaned == null) "已清空 Gist ID（下次同步將自動尋找或建立私密 Gist）" else "已更新 Gist ID",
            succeeded = null,
        )
    }

    public fun setGistAutoSyncEnabled(enabled: Boolean) {
        dictionarySyncSettings.gistAutoSyncEnabled = enabled
        refreshDictionarySyncMetadata()
    }

    public suspend fun syncDictionaryNow(): DictionarySyncOutcome {
        mutableDictionarySyncStatus.update {
            it.copy(
                isSyncing = true,
                statusMessage = "正在與 GitHub Gist 同步字典...",
                succeeded = null,
            )
        }
        val outcome = dictionarySyncEngine.syncNow(isOnline = currentIsOnline())
        applyDictionarySyncOutcome(outcome)
        return outcome
    }

    public suspend fun runScheduledDictionarySyncTick(): DictionarySyncOutcome {
        if (!dictionarySyncSettings.gistAutoSyncEnabled || !currentIsOnline()) {
            return dictionarySyncEngine.runScheduledSyncTick(isOnline = currentIsOnline())
        }
        mutableDictionarySyncStatus.update { it.copy(isSyncing = true) }
        val outcome = dictionarySyncEngine.runScheduledSyncTick(isOnline = true)
        applyDictionarySyncOutcome(outcome)
        return outcome
    }

    private fun applyDictionarySyncOutcome(outcome: DictionarySyncOutcome) {
        when (outcome) {
            is DictionarySyncOutcome.Synced -> {
                val timeLabel = formatSyncTimestamp(outcome.syncedAt)
                val msg =
                    if (outcome.createdNewGist) {
                        "已建立私密 Gist 並同步 ${outcome.activeEntryCount} 筆 · $timeLabel"
                    } else {
                        "已同步 ${outcome.activeEntryCount} 筆 · $timeLabel"
                    }
                mutableDictionarySyncStatus.update {
                    it.copy(
                        isSyncing = false,
                        gistId = outcome.gistId,
                        lastSyncedAt = outcome.syncedAt,
                        statusMessage = msg,
                        succeeded = true,
                    )
                }
                notifyDictionaryChanged()
            }

            is DictionarySyncOutcome.NotModified -> {
                val timeLabel = formatSyncTimestamp(outcome.syncedAt)
                mutableDictionarySyncStatus.update {
                    it.copy(
                        isSyncing = false,
                        gistId = outcome.gistId,
                        lastSyncedAt = outcome.syncedAt,
                        statusMessage = "已是最新（${outcome.activeEntryCount} 筆）· $timeLabel",
                        succeeded = true,
                    )
                }
            }

            is DictionarySyncOutcome.Failed -> {
                mutableDictionarySyncStatus.update {
                    it.copy(
                        isSyncing = false,
                        statusMessage = outcome.error.userFacingMessage,
                        succeeded = false,
                    )
                }
            }

            DictionarySyncOutcome.SkippedNoToken,
            DictionarySyncOutcome.SkippedDisabled,
            DictionarySyncOutcome.SkippedOffline,
            -> {
                mutableDictionarySyncStatus.update { it.copy(isSyncing = false) }
            }

            DictionarySyncOutcome.SkippedInFlight -> {
                // Keep isSyncing = true while the active single-flight sync completes.
            }
        }
    }

    private fun currentIsOnline(): Boolean = onlineStateOverride?.invoke() ?: networkMonitor.isOnline.value

    private fun formatSyncTimestamp(instant: Instant): String =
        SYNC_TIME_FORMATTER.format(instant.atZone(ZoneId.systemDefault()))

    private fun observeAudioLevels() {
        appScope.launch {
            audioCapture.audioLevels.collect { packet ->
                val snapshot =
                    coordinator.ingestPcm16AudioLevel(
                        pcm16Samples = packet.pcm16Samples,
                        timestampSeconds = packet.timestampSeconds,
                    )
                val current = mutableWaveformBars.value
                val next = ArrayList<Float>(WaveformView.BAR_COUNT)
                for (i in 1 until current.size) {
                    next.add(current[i])
                }
                next.add(snapshot.normalizedLevel.coerceIn(0.08f, 1.0f))
                mutableWaveformBars.value = next
            }
        }
    }

    private fun startDueRetryScheduler() {
        appScope.launch {
            while (isActive) {
                delay(DUE_RETRY_POLL_INTERVAL_MS)
                if (currentIsOnline() && coordinator.hudState !is HUDState.Recording) {
                    val results = coordinator.processDueRetries()
                    if (results.isNotEmpty()) {
                        notifyRecordingsChanged()
                    }
                }
            }
        }
    }

    private fun startDictionarySyncScheduler() {
        appScope.launch {
            while (isActive) {
                delay(GitHubGistDictionarySyncEngine.AUTO_SYNC_INTERVAL_MS)
                runScheduledDictionarySyncTick()
            }
        }
    }

    private fun handleDeliveryEvent(event: DeliveryEvent) {
        when (event) {
            is DeliveryEvent.Pasted -> {
                mutableStatusMessage.value = "已整理並輸入文字"
            }

            is DeliveryEvent.ShowCopyPopup -> {
                mutableCopyPopupRecord.value = event.record
                mutableStatusMessage.value = "轉錄完成，點此複製文字"
                if (!mainActivityResumed) {
                    FlowmingoRecordingService.showCopyResultNotification(
                        context = appContext,
                        record = event.record,
                        isDelayedRetry = false,
                    )
                }
            }

            is DeliveryEvent.ShowDelayedNotification -> {
                mutableCopyPopupRecord.value = event.record
                mutableStatusMessage.value = "背景補轉錄完成，已存入歷史紀錄"
                FlowmingoRecordingService.showCopyResultNotification(
                    context = appContext,
                    record = event.record,
                    isDelayedRetry = true,
                )
            }

            DeliveryEvent.CancelledDiscarded -> {
                mutableStatusMessage.value = "錄音未滿 2 秒，已自動清理"
            }

            is DeliveryEvent.CancelledSaved -> {
                mutableStatusMessage.value = "錄音已保存於歷史紀錄，可隨時轉成文字"
            }

            is DeliveryEvent.TranscriptionScheduledForRetry -> {
                mutableStatusMessage.value = event.errorKind.userFacingSummary
                val delaySec =
                    event.record.nextRetryAt?.let { target ->
                        Duration.between(Instant.now(), target).seconds.coerceAtLeast(2L)
                    } ?: 2L
                FlowmingoRetryWorker.schedule(appContext, delaySeconds = delaySec)
            }

            is DeliveryEvent.TranscriptionActionRequired -> {
                mutableStatusMessage.value = event.errorKind.userFacingSummary
            }
        }
        notifyRecordingsChanged()
    }

    private fun startRecordingTimer() {
        recordingTimerJob?.cancel()
        mutableElapsedSeconds.value = 0
        recordingTimerJob =
            appScope.launch {
                val startMs = System.currentTimeMillis()
                while (isActive) {
                    delay(250L)
                    mutableElapsedSeconds.value = ((System.currentTimeMillis() - startMs) / 1000L).toInt()
                }
            }
    }

    private fun stopRecordingTimer() {
        recordingTimerJob?.cancel()
        recordingTimerJob = null
        mutableElapsedSeconds.value = 0
    }

    private fun resetWaveform() {
        mutableWaveformBars.value = List(WaveformView.BAR_COUNT) { 0.08f }
    }

    private companion object {
        private const val DUE_RETRY_POLL_INTERVAL_MS: Long = 5_000L
        private val SYNC_TIME_FORMATTER: DateTimeFormatter =
            DateTimeFormatter.ofPattern("HH:mm:ss", Locale.getDefault())
    }
}
