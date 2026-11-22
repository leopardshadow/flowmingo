package com.flowmingo.core.coordinator

import com.flowmingo.core.audio.AudioMeterSnapshot
import com.flowmingo.core.audio.SilentMicWatchdog
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DeliveryEvent
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.HUDState
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionError
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.model.TranscriptionRequest
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.provider.GeminiAudioProvider
import com.flowmingo.core.retry.NetworkConnectivity
import com.flowmingo.core.storage.CrashRecoveryReport
import com.flowmingo.core.storage.VaultException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.File
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.util.UUID

/**
 * Orchestrates Zero-Audio-Loss recording, pre-upload compression, transcription,
 * crash & retry recovery, and smart output delivery.
 */
public class DictationCoordinator(
    public val dependencies: DictationCoordinatorDependencies,
    private val onHudStateChange: (suspend (HUDState) -> Unit)? = null,
    private val onDeliveryEvent: (suspend (DeliveryEvent) -> Unit)? = null,
) {
    private val mutex: Mutex = Mutex()
    private val silentWatchdog: SilentMicWatchdog = SilentMicWatchdog()
    private val recordedEvents: MutableList<DeliveryEvent> = mutableListOf()
    private val inFlightRecordIds: MutableSet<String> = mutableSetOf()

    @Volatile
    private var currentHudState: HUDState = HUDState.Idle

    @Volatile
    private var currentActiveRecordId: String? = null

    @Volatile
    private var activeMicDeviceName: String? = null

    @Volatile
    private var currentConnectivity: NetworkConnectivity = NetworkConnectivity.ONLINE

    public val hudState: HUDState
        get() = currentHudState

    public val deliveryEvents: List<DeliveryEvent>
        get() = synchronized(recordedEvents) { recordedEvents.toList() }

    public val activeRecordId: String?
        get() = currentActiveRecordId

    public val connectivity: NetworkConnectivity
        get() = currentConnectivity

    public suspend fun bootstrap(): CrashRecoveryReport =
        mutex.withLock {
            dependencies.vault.performCrashRecovery(now = dependencies.clock.now())
        }

    public suspend fun startRecording(): RecordingRecord =
        mutex.withLock {
            val now = dependencies.clock.now()
            val recordId = UUID.randomUUID().toString()
            val format = dependencies.defaultRecordingFormat
            val relativePath = "$recordId.${format.fileExtension}"
            val audioFile = dependencies.vault.audioFile(relativePath)
            val focusContext = dependencies.focusDetector.currentFocus()

            val initialRecord =
                RecordingRecord(
                    id = recordId,
                    createdAt = now,
                    updatedAt = now,
                    status = RecordingStatus.RECORDING,
                    audioRelativePath = relativePath,
                    audioFormat = format,
                    targetAppBundleId = focusContext.appBundleId,
                )

            // Zero Audio Loss Invariant 1: Write-ahead DB row before/as audio streams to disk.
            dependencies.vault.insertRecording(initialRecord)

            val startInfo =
                try {
                    dependencies.audioCapture.startRecording(audioFile)
                } catch (t: Throwable) {
                    runCatching {
                        dependencies.vault.deleteRecording(recordId, AudioDeletionMode.RECORD_AND_AUDIO)
                    }
                    clearActiveRecordingContextLocked()
                    updateHudLocked(HUDState.Idle)
                    throw t
                }

            val updatedRecord =
                initialRecord.copy(
                    micDeviceName = startInfo.micDeviceName,
                    updatedAt = dependencies.clock.now(),
                )
            dependencies.vault.updateRecording(updatedRecord)

            currentActiveRecordId = recordId
            activeMicDeviceName = startInfo.micDeviceName
            silentWatchdog.reset()

            updateHudLocked(
                HUDState.Recording(
                    recordId = recordId,
                    micDeviceName = startInfo.micDeviceName,
                    silentWarning = false,
                ),
            )
            updatedRecord
        }

    public suspend fun ingestAudioLevel(
        samples: FloatArray,
        timestampSeconds: Double,
    ): AudioMeterSnapshot =
        mutex.withLock {
            val snapshot = silentWatchdog.ingest(samples, timestampSeconds)
            syncSilentWarningHudLocked(snapshot)
            snapshot
        }

    public suspend fun ingestPcm16AudioLevel(
        pcm16Samples: ShortArray,
        timestampSeconds: Double,
    ): AudioMeterSnapshot =
        mutex.withLock {
            val snapshot = silentWatchdog.ingest(pcm16Samples, timestampSeconds)
            syncSilentWarningHudLocked(snapshot)
            snapshot
        }

    public suspend fun resetSilentWatchdog(micDeviceName: String) {
        mutex.withLock {
            silentWatchdog.reset()
            activeMicDeviceName = micDeviceName
            val activeId = currentActiveRecordId
            if (activeId != null) {
                dependencies.vault.fetchRecording(activeId)?.let { activeRecord ->
                    dependencies.vault.updateRecording(
                        activeRecord.copy(
                            micDeviceName = micDeviceName,
                            updatedAt = dependencies.clock.now(),
                        ),
                    )
                }
                if (currentHudState is HUDState.Recording) {
                    updateHudLocked(
                        HUDState.Recording(
                            recordId = activeId,
                            micDeviceName = micDeviceName,
                            silentWarning = false,
                        ),
                    )
                }
            }
        }
    }

    public suspend fun cancelRecording() {
        mutex.withLock {
            val recordId = currentActiveRecordId
            val record = recordId?.let { dependencies.vault.fetchRecording(it) }
            if (recordId == null || record == null) {
                clearActiveRecordingContextLocked()
                updateHudLocked(HUDState.Idle)
                return
            }

            val stopInfo = dependencies.audioCapture.cancelRecording()
            clearActiveRecordingContextLocked()

            if (stopInfo.durationSeconds < dependencies.cancelSaveThresholdSeconds) {
                dependencies.vault.deleteRecording(recordId, AudioDeletionMode.RECORD_AND_AUDIO)
                updateHudLocked(HUDState.Idle)
                emitLocked(DeliveryEvent.CancelledDiscarded)
            } else {
                val actualSize = validatedAudioSizeBytes(record, stopInfo.fileSizeBytes)
                val saved =
                    record.copy(
                        status = RecordingStatus.CANCELLED_SAVED,
                        durationSeconds = stopInfo.durationSeconds,
                        audioSizeBytes = actualSize,
                        updatedAt = dependencies.clock.now(),
                    )
                dependencies.vault.updateRecording(saved)
                updateHudLocked(HUDState.Idle)
                emitLocked(DeliveryEvent.CancelledSaved(saved))
            }
        }
    }

    public suspend fun transcribeCancelled(id: String): RecordingRecord = prepareAndRetryRecord(id)

    public suspend fun stopRecordingAndTranscribe(): RecordingRecord {
        val transition =
            mutex.withLock {
                val recordId = currentActiveRecordId ?: throw VaultException.RecordNotFound("none")
                val record =
                    dependencies.vault.fetchRecording(recordId) ?: throw VaultException.RecordNotFound(recordId)

                val stopFocus = dependencies.focusDetector.currentFocus()
                val stopInfo = dependencies.audioCapture.stopRecording()
                clearActiveRecordingContextLocked()

                val actualSize = validatedAudioSizeBytes(record, stopInfo.fileSizeBytes)
                val now = dependencies.clock.now()
                val stoppedRecord =
                    record.copy(
                        durationSeconds = stopInfo.durationSeconds,
                        audioSizeBytes = actualSize,
                        targetAppBundleId = stopFocus.appBundleId,
                        updatedAt = now,
                    )

                // Zero Audio Loss Invariant 2: Verify file exists and has valid audio payload before advancing.
                if (actualSize <= 0L) {
                    val corrupted =
                        stoppedRecord.copy(
                            status = RecordingStatus.FAILED_ACTION_REQUIRED,
                            errorKind = TranscriptionErrorKind.AUDIO_CORRUPTED,
                            errorMessage = "Recorded audio file is missing, empty, or header-only",
                        )
                    dependencies.vault.updateRecording(corrupted)
                    updateHudLocked(
                        HUDState.ActionRequired(
                            recordId = corrupted.id,
                            errorKind = TranscriptionErrorKind.AUDIO_CORRUPTED,
                            errorMessage =
                                corrupted.errorMessage ?: TranscriptionErrorKind.AUDIO_CORRUPTED.userFacingSummary,
                        ),
                    )
                    emitLocked(
                        DeliveryEvent.TranscriptionActionRequired(
                            record = corrupted,
                            errorKind = TranscriptionErrorKind.AUDIO_CORRUPTED,
                        ),
                    )
                    return corrupted
                }

                val pending = stoppedRecord.copy(status = RecordingStatus.RECORDED_PENDING)
                dependencies.vault.updateRecording(pending)
                StopTransition(recordId = pending.id, focusAppBundleId = stopFocus.appBundleId)
            }

        return transcribeRecord(
            id = transition.recordId,
            isDelayedRetry = false,
            originalFocusAppBundleId = transition.focusAppBundleId,
        )
    }

    public suspend fun retryRecording(id: String): RecordingRecord = prepareAndRetryRecord(id)

    public suspend fun handleConnectivityChange(newConnectivity: NetworkConnectivity): List<RecordingRecord> {
        val shouldTriggerRecovery =
            mutex.withLock {
                val previous = currentConnectivity
                currentConnectivity = newConnectivity
                previous == NetworkConnectivity.OFFLINE && newConnectivity == NetworkConnectivity.ONLINE
            }
        return if (shouldTriggerRecovery) {
            handleNetworkBecameReachable()
        } else {
            emptyList()
        }
    }

    public suspend fun handleNetworkBecameReachable(): List<RecordingRecord> {
        val pending =
            mutex.withLock {
                currentConnectivity = NetworkConnectivity.ONLINE
                runCatching { dependencies.vault.fetchRetryableRecordings() }.getOrElse { emptyList() }
            }

        val results = mutableListOf<RecordingRecord>()
        for (record in pending) {
            val updated = runCatching { retryRecording(record.id) }.getOrNull()
            if (updated != null) {
                results.add(updated)
            }
        }
        return results
    }

    public suspend fun processDueRetries(): List<RecordingRecord> {
        val dueRecords =
            mutex.withLock {
                if (currentConnectivity != NetworkConnectivity.ONLINE) {
                    emptyList()
                } else {
                    val now = dependencies.clock.now()
                    runCatching { dependencies.vault.fetchRetryableRecordings() }
                        .getOrElse { emptyList() }
                        .filter { record ->
                            val nextRetryAt = record.nextRetryAt
                            nextRetryAt == null || !nextRetryAt.isAfter(now)
                        }
                }
            }

        val results = mutableListOf<RecordingRecord>()
        for (record in dueRecords) {
            val updated = runCatching { retryRecording(record.id) }.getOrNull()
            if (updated != null) {
                results.add(updated)
            }
        }
        return results
    }

    private suspend fun prepareAndRetryRecord(id: String): RecordingRecord {
        val alreadyInFlightRecord =
            mutex.withLock {
                if (id in inFlightRecordIds) {
                    return@withLock dependencies.vault.fetchRecording(id) ?: throw VaultException.RecordNotFound(id)
                }
                val record = dependencies.vault.fetchRecording(id) ?: throw VaultException.RecordNotFound(id)
                val pending =
                    record.copy(
                        status = RecordingStatus.RECORDED_PENDING,
                        updatedAt = dependencies.clock.now(),
                    )
                dependencies.vault.updateRecording(pending)
                null
            }

        if (alreadyInFlightRecord != null) {
            return alreadyInFlightRecord
        }

        return transcribeRecord(
            id = id,
            isDelayedRetry = true,
            originalFocusAppBundleId = null,
        )
    }

    private suspend fun transcribeRecord(
        id: String,
        isDelayedRetry: Boolean,
        originalFocusAppBundleId: String?,
    ): RecordingRecord {
        // Phase 1 (under mutex): Deduplicate in-flight IDs, mark TRANSCRIBING, snapshot config & update HUD.
        val phase1 =
            mutex.withLock {
                if (!inFlightRecordIds.add(id)) {
                    val existing = dependencies.vault.fetchRecording(id) ?: throw VaultException.RecordNotFound(id)
                    return existing
                }
                try {
                    val fetched = dependencies.vault.fetchRecording(id) ?: throw VaultException.RecordNotFound(id)
                    val transcribing =
                        fetched.copy(
                            status = RecordingStatus.TRANSCRIBING,
                            updatedAt = dependencies.clock.now(),
                        )
                    dependencies.vault.updateRecording(transcribing)

                    val rawApiKey = dependencies.apiKeyProvider.currentApiKey()
                    val apiKey = rawApiKey?.trim().orEmpty()
                    val dictionary = dependencies.vault.fetchDictionaryEntries(enabledOnly = true)

                    if (!isDelayedRetry && shouldUpdateHudLocked(transcribing.id, isDelayedRetry = false)) {
                        updateHudLocked(HUDState.Transcribing(transcribing.id))
                    }

                    TranscriptionPhase1Context(
                        record = transcribing,
                        apiKey = apiKey,
                        dictionary = dictionary,
                    )
                } catch (t: Throwable) {
                    inFlightRecordIds.remove(id)
                    throw t
                }
            }

        // Phase 2 (OUTSIDE mutex): Run compression and network upload without blocking recording or metering.
        var tempCompressedFile: File? = null
        return try {
            val prepared = prepareUploadAudio(phase1.record)
            tempCompressedFile = prepared.tempCompressedFile

            val result =
                executeTranscriptionRequest(
                    prepared = prepared,
                    apiKey = phase1.apiKey,
                    dictionary = phase1.dictionary,
                )

            // Phase 3 (re-acquire mutex): Persist COMPLETED (DB-First), promote/swap audio, update HUD & deliver.
            mutex.withLock {
                val completed =
                    persistCompletionAndPromoteAudio(
                        record = phase1.record,
                        result = result,
                        tempCompressedFile = tempCompressedFile,
                    )
                deliverOutputLocked(
                    record = completed,
                    isDelayedRetry = isDelayedRetry,
                    originalFocusAppBundleId = originalFocusAppBundleId,
                )
                completed
            }
        } catch (e: CancellationException) {
            tempCompressedFile?.delete()
            if (e is TimeoutCancellationException) {
                mutex.withLock {
                    handleTranscriptionFailureLocked(phase1.record, e, isDelayedRetry)
                }
            } else {
                throw e
            }
        } catch (t: Throwable) {
            tempCompressedFile?.delete()
            mutex.withLock {
                handleTranscriptionFailureLocked(phase1.record, t, isDelayedRetry)
            }
        } finally {
            withContext(NonCancellable) {
                mutex.withLock {
                    inFlightRecordIds.remove(id)
                }
            }
        }
    }

    private suspend fun prepareUploadAudio(record: RecordingRecord): PreparedUploadAudio {
        val relativePath = record.audioRelativePath
        val format = record.audioFormat
        if (relativePath == null || format == null) {
            throw TranscriptionError(TranscriptionErrorKind.AUDIO_CORRUPTED, "Audio path missing")
        }

        val sourceFile = dependencies.vault.audioFile(relativePath)
        val compressor = dependencies.audioCompressor
        val compressibleSource = format == AudioFormat.WAV || format == AudioFormat.CAF

        // Compress raw WAV/CAF into a temporary .tmp.m4a BEFORE uploading so Gemini receives compact audio/mp4,
        // keeping the original audio untouched until completion DB write succeeds.
        if (compressibleSource && compressor != null) {
            val tempFile = dependencies.vault.audioFile("${record.id}.tmp.m4a")
            runCatching { tempFile.delete() }
            try {
                compressor.compressToM4a(sourceFile = sourceFile, destinationFile = tempFile)
                val compressedBytes = if (tempFile.exists()) tempFile.readBytes() else ByteArray(0)
                if (compressedBytes.isNotEmpty()) {
                    return PreparedUploadAudio(
                        data = compressedBytes,
                        format = AudioFormat.M4A,
                        tempCompressedFile = tempFile,
                    )
                }
                runCatching { tempFile.delete() }
            } catch (_: Throwable) {
                runCatching { tempFile.delete() }
            }
        }

        val originalBytes =
            try {
                sourceFile.readBytes()
            } catch (_: Throwable) {
                throw TranscriptionError(TranscriptionErrorKind.AUDIO_CORRUPTED, "Unable to read audio file on disk")
            }

        if (originalBytes.isEmpty()) {
            throw TranscriptionError(TranscriptionErrorKind.AUDIO_CORRUPTED, "Audio file is empty")
        }

        return PreparedUploadAudio(
            data = originalBytes,
            format = format,
            tempCompressedFile = null,
        )
    }

    private suspend fun executeTranscriptionRequest(
        prepared: PreparedUploadAudio,
        apiKey: String,
        dictionary: List<DictionaryEntry>,
    ): TranscriptionResult {
        if (apiKey.isEmpty()) {
            throw TranscriptionError(TranscriptionErrorKind.AUTH_INVALID, "Gemini API Key is not configured")
        }

        val request =
            TranscriptionRequest(
                audioData = prepared.data,
                audioFormat = prepared.format,
                dictionaryEntries = dictionary,
                apiKey = apiKey,
            )
        return dependencies.provider.transcribe(request)
    }

    private suspend fun persistCompletionAndPromoteAudio(
        record: RecordingRecord,
        result: TranscriptionResult,
        tempCompressedFile: File?,
    ): RecordingRecord {
        var completed =
            record.copy(
                status = RecordingStatus.COMPLETED,
                rawTranscript = result.rawTranscript,
                polishedText = result.polishedText,
                detectedLanguages = result.detectedLanguages,
                providerId = result.providerId,
                latencyMs = result.latencyMs,
                errorKind = null,
                errorMessage = null,
                nextRetryAt = null,
                updatedAt = dependencies.clock.now(),
            )

        // Zero Audio Loss Invariant 5: DB-First before any output delivery or audio file swap.
        dependencies.vault.updateRecording(completed)

        val isCompressibleFormat =
            completed.audioFormat == AudioFormat.WAV || completed.audioFormat == AudioFormat.CAF
        if (tempCompressedFile != null && isCompressibleFormat) {
            val finalRelativePath = "${completed.id}.m4a"
            val finalFile = dependencies.vault.audioFile(finalRelativePath)
            try {
                promoteTempFile(tempCompressedFile, finalFile)
                completed =
                    dependencies.vault.swapAudioFile(
                        recordingId = completed.id,
                        newRelativePath = finalRelativePath,
                        newFormat = AudioFormat.M4A,
                    )
            } catch (_: Throwable) {
                runCatching { tempCompressedFile.delete() }
                // Safe fallback: preserve original WAV/CAF without failing completed transcript.
            }
        }
        return completed
    }

    private fun promoteTempFile(
        tempFile: File,
        finalFile: File,
    ) {
        finalFile.parentFile?.mkdirs()
        Files.move(
            tempFile.toPath(),
            finalFile.toPath(),
            StandardCopyOption.REPLACE_EXISTING,
        )
    }

    private suspend fun deliverOutputLocked(
        record: RecordingRecord,
        isDelayedRetry: Boolean,
        originalFocusAppBundleId: String?,
    ) {
        if (shouldUpdateHudLocked(record.id, isDelayedRetry)) {
            updateHudLocked(HUDState.Completed(record.id))
        }

        if (isDelayedRetry) {
            emitLocked(DeliveryEvent.ShowDelayedNotification(record))
            return
        }

        val currentFocus = dependencies.focusDetector.currentFocus()
        if (originalFocusAppBundleId != null && currentFocus.appBundleId != originalFocusAppBundleId) {
            emitLocked(DeliveryEvent.ShowDelayedNotification(record))
            return
        }

        if (!currentFocus.isTextInputFocused) {
            emitLocked(DeliveryEvent.ShowCopyPopup(record))
            return
        }

        try {
            dependencies.textInserter.insertText(record.polishedText.orEmpty())
            emitLocked(DeliveryEvent.Pasted(record))
        } catch (_: Throwable) {
            emitLocked(DeliveryEvent.ShowCopyPopup(record))
        }
    }

    private suspend fun handleTranscriptionFailureLocked(
        record: RecordingRecord,
        error: Throwable,
        isDelayedRetry: Boolean,
    ): RecordingRecord {
        val transcriptionError = GeminiAudioProvider.mapTransportError(error)
        val now = dependencies.clock.now()
        val decision =
            dependencies.retryPolicy.decide(
                errorKind = transcriptionError.kind,
                currentRetryCount = record.retryCount,
                now = now,
            )

        val updated =
            record.copy(
                status = decision.nextStatus,
                errorKind = transcriptionError.kind,
                errorMessage = transcriptionError.message,
                nextRetryAt = decision.nextRetryAt,
                updatedAt = now,
                retryCount =
                    if (decision.nextStatus == RecordingStatus.RETRYING_SCHEDULED) {
                        record.retryCount + 1
                    } else {
                        record.retryCount
                    },
            )
        dependencies.vault.updateRecording(updated)

        val canUpdateHud = shouldUpdateHudLocked(updated.id, isDelayedRetry)
        if (decision.nextStatus == RecordingStatus.RETRYING_SCHEDULED) {
            if (canUpdateHud) {
                updateHudLocked(
                    HUDState.Retrying(
                        recordId = updated.id,
                        errorKind = transcriptionError.kind,
                        errorMessage = transcriptionError.message,
                        nextRetryAt = decision.nextRetryAt,
                    ),
                )
            }
            emitLocked(
                DeliveryEvent.TranscriptionScheduledForRetry(
                    record = updated,
                    errorKind = transcriptionError.kind,
                ),
            )
        } else {
            if (canUpdateHud) {
                updateHudLocked(
                    HUDState.ActionRequired(
                        recordId = updated.id,
                        errorKind = transcriptionError.kind,
                        errorMessage = transcriptionError.message,
                    ),
                )
            }
            emitLocked(
                DeliveryEvent.TranscriptionActionRequired(
                    record = updated,
                    errorKind = transcriptionError.kind,
                ),
            )
        }
        return updated
    }

    private fun validatedAudioSizeBytes(
        record: RecordingRecord,
        reportedSize: Long,
    ): Long {
        val relativePath = record.audioRelativePath ?: return 0L
        val file = dependencies.vault.audioFile(relativePath)
        if (!file.exists() || !file.isFile) {
            return 0L
        }
        if (record.audioFormat == AudioFormat.WAV && WavFileHelper.hasRiffWaveHeader(file)) {
            val wavInfo = WavFileHelper.finalizeOrRepairHeader(file) ?: return 0L
            return if (wavInfo.dataSizeBytes > 0L) file.length() else 0L
        }
        val diskSize = file.length()
        return if (diskSize > 0L) diskSize else reportedSize.coerceAtMost(0L)
    }

    private suspend fun syncSilentWarningHudLocked(snapshot: AudioMeterSnapshot) {
        val activeId = currentActiveRecordId
        if (activeId != null && currentHudState is HUDState.Recording) {
            val nextHud =
                HUDState.Recording(
                    recordId = activeId,
                    micDeviceName = activeMicDeviceName,
                    silentWarning = snapshot.isSilentWarningActive,
                )
            if (nextHud != currentHudState) {
                updateHudLocked(nextHud)
            }
        }
    }

    private fun clearActiveRecordingContextLocked() {
        currentActiveRecordId = null
        activeMicDeviceName = null
        silentWatchdog.reset()
    }

    private fun shouldUpdateHudLocked(
        recordId: String,
        isDelayedRetry: Boolean,
    ): Boolean {
        val activeId = currentActiveRecordId
        if (activeId != null && activeId != recordId) {
            return false
        }
        if (isDelayedRetry) {
            return when (currentHudState) {
                is HUDState.Recording, is HUDState.Transcribing -> false
                is HUDState.Idle, is HUDState.Retrying, is HUDState.ActionRequired, is HUDState.Completed -> true
            }
        }
        return true
    }

    private suspend fun updateHudLocked(state: HUDState) {
        currentHudState = state
        onHudStateChange?.invoke(state)
    }

    private suspend fun emitLocked(event: DeliveryEvent) {
        synchronized(recordedEvents) {
            recordedEvents.add(event)
        }
        onDeliveryEvent?.invoke(event)
    }

    private data class StopTransition(
        val recordId: String,
        val focusAppBundleId: String?,
    )

    private data class TranscriptionPhase1Context(
        val record: RecordingRecord,
        val apiKey: String,
        val dictionary: List<DictionaryEntry>,
    )

    private data class PreparedUploadAudio(
        val data: ByteArray,
        val format: AudioFormat,
        val tempCompressedFile: File?,
    )
}
