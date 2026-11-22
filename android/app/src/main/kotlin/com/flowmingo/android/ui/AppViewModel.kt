package com.flowmingo.android.ui

import android.app.Application
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.flowmingo.android.FlowmingoAppContainer
import com.flowmingo.android.FlowmingoApplication
import com.flowmingo.android.audio.AudioInputDevice
import com.flowmingo.android.data.ConnectionTestResult
import com.flowmingo.android.data.StorageSummary
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.HUDState
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.SyncStatus
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import java.time.Instant
import java.util.Locale
import java.util.UUID

public enum class HistoryFilter(
    public val label: String,
) {
    ALL("全部"),
    PENDING_RETRY("待重試"),
    CANCELLED("已取消"),
    COMPLETED("已完成"),
}

public data class FlowmingoUiState(
    val hudState: HUDState = HUDState.Idle,
    val waveformBars: List<Float> = List(24) { 0.08f },
    val elapsedRecordingSeconds: Int = 0,
    val activeMicName: String = "系統預設麥克風",
    val isOnline: Boolean = true,
    val copyPopupRecord: RecordingRecord? = null,
    val statusBannerMessage: String? = null,
    val recordings: List<RecordingRecord> = emptyList(),
    val searchQuery: String = "",
    val selectedFilter: HistoryFilter = HistoryFilter.ALL,
    val playingRecordId: String? = null,
    val dictionaryEntries: List<DictionaryEntry> = emptyList(),
    val hasGistToken: Boolean = false,
    val gistId: String = "",
    val gistAutoSyncEnabled: Boolean = true,
    val isDictionarySyncing: Boolean = false,
    val dictionarySyncStatusMessage: String? = null,
    val dictionarySyncSucceeded: Boolean? = null,
    val dictionaryLastSyncedAt: Instant? = null,
    val storageSummary: StorageSummary = StorageSummary(0, 0, 0L),
    val selectedModel: String = "gemini-3.5-flash-lite",
    val hasApiKey: Boolean = false,
    val isTestingConnection: Boolean = false,
    val connectionTestMessage: String? = null,
    val connectionTestSucceeded: Boolean? = null,
    val inputDevices: List<AudioInputDevice> = emptyList(),
    val selectedInputDeviceId: Int? = null,
)

/**
 * Shared Compose [AndroidViewModel] exposing reactive [FlowmingoUiState] backed by [FlowmingoAppContainer].
 */
public class AppViewModel internal constructor(
    application: Application,
    private val container: FlowmingoAppContainer,
) : AndroidViewModel(application) {
    public constructor(application: Application) : this(
        application = application,
        container = (application as FlowmingoApplication).container,
    )

    @OptIn(ExperimentalSerializationApi::class)
    private val json: Json =
        Json {
            ignoreUnknownKeys = true
            prettyPrint = true
            encodeDefaults = true
            explicitNulls = false
        }

    private val mutableUiState: MutableStateFlow<FlowmingoUiState> =
        MutableStateFlow(
            FlowmingoUiState(
                selectedModel = container.preferences.selectedModel,
                hasApiKey = container.apiKeyStore.hasApiKey(),
                hasGistToken = container.dictionarySyncStatus.value.hasToken,
                gistId = container.dictionarySyncStatus.value.gistId,
                gistAutoSyncEnabled = container.dictionarySyncStatus.value.autoSyncEnabled,
                isDictionarySyncing = container.dictionarySyncStatus.value.isSyncing,
                dictionarySyncStatusMessage = container.dictionarySyncStatus.value.statusMessage,
                dictionarySyncSucceeded = container.dictionarySyncStatus.value.succeeded,
                dictionaryLastSyncedAt = container.dictionarySyncStatus.value.lastSyncedAt,
                selectedInputDeviceId = container.preferences.selectedAudioInputDeviceId,
                activeMicName = container.activeMicName.value,
                inputDevices = container.listInputDevices(),
            ),
        )
    public val uiState: StateFlow<FlowmingoUiState> = mutableUiState.asStateFlow()

    init {
        observeContainer()
        refreshAllData()
    }

    private fun observeContainer() {
        viewModelScope.launch {
            container.hudState.collect { hud ->
                mutableUiState.update { it.copy(hudState = hud) }
            }
        }
        viewModelScope.launch {
            container.waveformBars.collect { bars ->
                mutableUiState.update { it.copy(waveformBars = bars) }
            }
        }
        viewModelScope.launch {
            container.elapsedRecordingSeconds.collect { seconds ->
                mutableUiState.update { it.copy(elapsedRecordingSeconds = seconds) }
            }
        }
        viewModelScope.launch {
            container.activeMicName.collect { micName ->
                mutableUiState.update { it.copy(activeMicName = micName) }
            }
        }
        viewModelScope.launch {
            container.networkMonitor.isOnline.collect { online ->
                mutableUiState.update { it.copy(isOnline = online) }
            }
        }
        viewModelScope.launch {
            container.copyPopupRecord.collect { record ->
                mutableUiState.update { it.copy(copyPopupRecord = record) }
            }
        }
        viewModelScope.launch {
            container.statusMessage.collect { message ->
                mutableUiState.update { it.copy(statusBannerMessage = message) }
            }
        }
        viewModelScope.launch {
            container.playbackManager.playingRecordId.collect { playingId ->
                mutableUiState.update { it.copy(playingRecordId = playingId) }
            }
        }
        viewModelScope.launch {
            container.recordingsRevision.collect {
                refreshRecordingsAndStorage()
            }
        }
        viewModelScope.launch {
            container.dictionaryRevision.collect {
                refreshDictionary()
            }
        }
        viewModelScope.launch {
            container.dictionarySyncStatus.collect { syncStatus ->
                mutableUiState.update {
                    it.copy(
                        hasGistToken = syncStatus.hasToken,
                        gistId = syncStatus.gistId,
                        gistAutoSyncEnabled = syncStatus.autoSyncEnabled,
                        isDictionarySyncing = syncStatus.isSyncing,
                        dictionarySyncStatusMessage = syncStatus.statusMessage,
                        dictionarySyncSucceeded = syncStatus.succeeded,
                        dictionaryLastSyncedAt = syncStatus.lastSyncedAt,
                    )
                }
            }
        }
    }

    public fun refreshAllData() {
        viewModelScope.launch {
            container.awaitBootstrap()
            refreshRecordingsAndStorage()
            refreshDictionary()
            refreshInputDevices()
        }
    }

    public fun toggleRecording() {
        viewModelScope.launch {
            container.toggleRecording()
        }
    }

    public fun cancelRecording() {
        viewModelScope.launch {
            container.cancelRecording()
        }
    }

    public fun retryRecording(id: String) {
        viewModelScope.launch {
            container.retryRecording(id)
        }
    }

    public fun transcribeCancelled(id: String) {
        viewModelScope.launch {
            container.transcribeCancelled(id)
        }
    }

    public fun updateSearchQuery(query: String) {
        mutableUiState.update { it.copy(searchQuery = query) }
        viewModelScope.launch { refreshRecordingsAndStorage() }
    }

    public fun updateHistoryFilter(filter: HistoryFilter) {
        mutableUiState.update { it.copy(selectedFilter = filter) }
        viewModelScope.launch { refreshRecordingsAndStorage() }
    }

    public fun togglePlayback(record: RecordingRecord) {
        val relativePath = record.audioRelativePath ?: return
        val file = container.vault.audioFile(relativePath)
        container.playbackManager.togglePlayback(record.id, file)
    }

    public fun deleteRecording(
        id: String,
        mode: AudioDeletionMode,
    ) {
        viewModelScope.launch {
            if (container.playbackManager.playingRecordId.value == id) {
                container.playbackManager.stop()
            }
            runCatching {
                container.vault.deleteRecording(id, mode)
            }.onSuccess {
                refreshRecordingsAndStorage()
            }
        }
    }

    public fun saveDictionaryEntry(
        existingId: String?,
        term: String,
        rawHints: String,
        note: String?,
        enabled: Boolean,
    ) {
        val cleanedTerm = term.trim()
        if (cleanedTerm.isEmpty()) {
            return
        }
        val parsedHints = parseHints(rawHints)
        val cleanedNote = note?.trim()?.takeIf { it.isNotEmpty() }
        val now = Instant.now()

        // Local-only SQLite write marked PENDING_UPLOAD; never triggers an immediate Gist API call.
        viewModelScope.launch {
            val existing = existingId?.let { container.vault.fetchDictionaryEntry(it) }
            val entry =
                DictionaryEntry(
                    id = existing?.id ?: UUID.randomUUID().toString(),
                    term = cleanedTerm,
                    hints = parsedHints,
                    note = cleanedNote,
                    enabled = enabled,
                    createdAt = existing?.createdAt ?: now,
                    updatedAt = now,
                    deletedAt = null,
                    syncStatus = SyncStatus.PENDING_UPLOAD,
                )
            container.vault.upsertDictionaryEntry(entry)
            refreshDictionary()
        }
    }

    public fun toggleDictionaryEntryEnabled(entry: DictionaryEntry) {
        viewModelScope.launch {
            container.vault.upsertDictionaryEntry(
                entry.copy(
                    enabled = !entry.enabled,
                    updatedAt = Instant.now(),
                    deletedAt = null,
                    syncStatus = SyncStatus.PENDING_UPLOAD,
                ),
            )
            refreshDictionary()
        }
    }

    public fun deleteDictionaryEntry(id: String) {
        viewModelScope.launch {
            container.vault.deleteDictionaryEntry(id)
            refreshDictionary()
        }
    }

    public fun exportDictionaryJson(): String =
        json.encodeToString(mutableUiState.value.dictionaryEntries.filter { it.deletedAt == null })

    public fun importDictionaryJson(rawJson: String): Result<Int> =
        try {
            val entries = json.decodeFromString<List<DictionaryEntry>>(rawJson.trim())
            val validEntries = entries.filter { it.term.isNotBlank() && it.deletedAt == null }
            viewModelScope.launch {
                val now = Instant.now()
                for (entry in validEntries) {
                    container.vault.upsertDictionaryEntry(
                        entry.copy(
                            id = entry.id.trim().lowercase(Locale.ROOT),
                            term = entry.term.trim(),
                            hints = entry.hints.map { it.trim() }.filter { it.isNotEmpty() },
                            updatedAt = now,
                            deletedAt = null,
                            syncStatus = SyncStatus.PENDING_UPLOAD,
                        ),
                    )
                }
                refreshDictionary()
            }
            Result.success(validEntries.size)
        } catch (e: Exception) {
            Result.failure(e)
        }

    public fun saveGistToken(token: String) {
        viewModelScope.launch {
            val result =
                runCatching {
                    withContext(Dispatchers.IO) {
                        container.gistTokenStore.saveToken(token)
                        container.gistTokenStore.hasToken()
                    }
                }
            result.fold(
                onSuccess = { stored ->
                    container.refreshDictionarySyncMetadata(
                        hasTokenOverride = stored,
                        statusMessage = if (stored) "已安全儲存 GitHub Token（Android Keystore 加密）" else "已清除 GitHub Token",
                        succeeded = if (stored) true else null,
                    )
                },
                onFailure = { error ->
                    val msg = "無法加密儲存 GitHub Token：${error.message ?: "Android Keystore 錯誤"}"
                    container.reportStatusMessage(msg)
                    container.refreshDictionarySyncMetadata(
                        statusMessage = msg,
                        succeeded = false,
                    )
                },
            )
        }
    }

    public fun clearGistToken() {
        viewModelScope.launch {
            val result =
                runCatching {
                    withContext(Dispatchers.IO) {
                        container.gistTokenStore.clearToken()
                    }
                }
            result.fold(
                onSuccess = {
                    container.refreshDictionarySyncMetadata(
                        hasTokenOverride = false,
                        statusMessage = "已清除 GitHub Token",
                        succeeded = null,
                    )
                },
                onFailure = { error ->
                    val msg = "無法清除 GitHub Token：${error.message ?: "儲存空間錯誤"}"
                    container.reportStatusMessage(msg)
                    container.refreshDictionarySyncMetadata(
                        statusMessage = msg,
                        succeeded = false,
                    )
                },
            )
        }
    }

    public fun updateGistId(gistId: String) {
        container.updateGistId(gistId)
    }

    public fun setGistAutoSyncEnabled(enabled: Boolean) {
        container.setGistAutoSyncEnabled(enabled)
    }

    public fun syncDictionaryNow() {
        viewModelScope.launch {
            container.syncDictionaryNow()
            refreshDictionary()
        }
    }

    public fun runScheduledDictionarySyncTick() {
        viewModelScope.launch {
            container.runScheduledDictionarySyncTick()
            refreshDictionary()
        }
    }

    public fun saveApiKey(apiKey: String) {
        viewModelScope.launch {
            val result =
                runCatching {
                    withContext(Dispatchers.IO) {
                        container.apiKeyStore.saveApiKey(apiKey)
                        container.apiKeyStore.hasApiKey()
                    }
                }
            result.fold(
                onSuccess = { stored ->
                    mutableUiState.update {
                        it.copy(
                            hasApiKey = stored,
                            connectionTestMessage = null,
                            connectionTestSucceeded = null,
                        )
                    }
                },
                onFailure = { error ->
                    val msg = "無法加密儲存 API Key：${error.message ?: "Android Keystore 錯誤"}"
                    container.reportStatusMessage(msg)
                    mutableUiState.update {
                        it.copy(
                            connectionTestMessage = msg,
                            connectionTestSucceeded = false,
                        )
                    }
                },
            )
        }
    }

    public fun clearApiKey() {
        viewModelScope.launch {
            val result =
                runCatching {
                    withContext(Dispatchers.IO) {
                        container.apiKeyStore.clearApiKey()
                    }
                }
            result.fold(
                onSuccess = {
                    mutableUiState.update {
                        it.copy(
                            hasApiKey = false,
                            connectionTestMessage = "已清除 API Key",
                            connectionTestSucceeded = null,
                        )
                    }
                },
                onFailure = { error ->
                    val msg = "無法清除 API Key：${error.message ?: "儲存空間錯誤"}"
                    container.reportStatusMessage(msg)
                    mutableUiState.update {
                        it.copy(
                            connectionTestMessage = msg,
                            connectionTestSucceeded = false,
                        )
                    }
                },
            )
        }
    }

    public fun testGeminiConnection(draftApiKey: String) {
        viewModelScope.launch {
            val keyToTest = draftApiKey.trim().ifEmpty { container.apiKeyStore.currentApiKey().orEmpty() }
            val model = mutableUiState.value.selectedModel
            mutableUiState.update {
                it.copy(
                    isTestingConnection = true,
                    connectionTestMessage = "正在測試連線...",
                    connectionTestSucceeded = null,
                )
            }
            val result = container.httpClient.testGeminiConnection(apiKey = keyToTest, model = model)
            when (result) {
                is ConnectionTestResult.Success -> {
                    mutableUiState.update {
                        it.copy(
                            isTestingConnection = false,
                            connectionTestSucceeded = true,
                            connectionTestMessage = "連線成功：${result.model}（${result.latencyMs} ms）",
                        )
                    }
                }

                is ConnectionTestResult.Failure -> {
                    mutableUiState.update {
                        it.copy(
                            isTestingConnection = false,
                            connectionTestSucceeded = false,
                            connectionTestMessage = result.message,
                        )
                    }
                }
            }
        }
    }

    public fun selectModel(model: String) {
        val cleaned = model.trim()
        if (cleaned.isEmpty()) {
            return
        }
        container.preferences.selectedModel = cleaned
        mutableUiState.update {
            it.copy(
                selectedModel = container.preferences.selectedModel,
                connectionTestMessage = null,
                connectionTestSucceeded = null,
            )
        }
    }

    public fun refreshInputDevices() {
        mutableUiState.update {
            it.copy(
                inputDevices = container.listInputDevices(),
                selectedInputDeviceId = container.preferences.selectedAudioInputDeviceId,
            )
        }
    }

    public fun selectAudioInputDevice(deviceId: Int?) {
        viewModelScope.launch {
            container.switchAudioInputDevice(deviceId)
            mutableUiState.update {
                it.copy(
                    selectedInputDeviceId = deviceId,
                    inputDevices = container.listInputDevices(),
                )
            }
        }
    }

    public fun cycleNextAudioInputDevice() {
        viewModelScope.launch {
            container.cycleNextAudioInputDevice()
            mutableUiState.update {
                it.copy(
                    selectedInputDeviceId = container.preferences.selectedAudioInputDeviceId,
                    inputDevices = container.listInputDevices(),
                )
            }
        }
    }

    public fun cleanupCompletedAudioOnly() {
        viewModelScope.launch {
            container.playbackManager.stop()
            container.vault.deleteCompletedAudioFiles()
            refreshRecordingsAndStorage()
        }
    }

    public fun copyToClipboard(text: String) {
        val clipboard = getApplication<Application>().getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        clipboard?.setPrimaryClip(ClipData.newPlainText("Flowmingo", text))
    }

    public fun dismissCopyPopup() {
        container.dismissCopyPopup()
    }

    public fun clearStatusBanner() {
        container.clearStatusMessage()
    }

    private suspend fun refreshRecordingsAndStorage() {
        val filter = mutableUiState.value.selectedFilter
        val query =
            mutableUiState.value.searchQuery
                .trim()
                .takeIf { it.isNotEmpty() }

        val records =
            when (filter) {
                HistoryFilter.ALL -> container.vault.fetchRecordings(status = null, searchQuery = query)
                HistoryFilter.COMPLETED ->
                    container.vault.fetchRecordings(status = RecordingStatus.COMPLETED, searchQuery = query)

                HistoryFilter.CANCELLED ->
                    container.vault.fetchRecordings(status = RecordingStatus.CANCELLED_SAVED, searchQuery = query)

                HistoryFilter.PENDING_RETRY ->
                    container.vault
                        .fetchRecordings(status = null, searchQuery = query)
                        .filter {
                            it.status == RecordingStatus.RETRYING_SCHEDULED ||
                                it.status == RecordingStatus.FAILED_ACTION_REQUIRED ||
                                it.status == RecordingStatus.RECORDED_PENDING ||
                                it.status == RecordingStatus.TRANSCRIBING
                        }
            }
        val summary = container.vault.computeStorageSummary()
        mutableUiState.update {
            it.copy(
                recordings = records,
                storageSummary = summary,
            )
        }
    }

    private suspend fun refreshDictionary() {
        val entries = container.vault.fetchDictionaryEntries(enabledOnly = false)
        mutableUiState.update { it.copy(dictionaryEntries = entries) }
    }

    public companion object {
        public fun parseHints(rawHints: String): List<String> =
            rawHints
                .split(",", "，", "、", "\n")
                .map { it.trim() }
                .filter { it.isNotEmpty() }
                .distinct()
    }
}
