package com.flowmingo.core.coordinator

import com.flowmingo.core.model.AudioCaptureStartInfo
import com.flowmingo.core.model.AudioCaptureStopInfo
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.FocusContext
import com.flowmingo.core.provider.TranscriptionProvider
import com.flowmingo.core.retry.ProactiveRetryPolicy
import com.flowmingo.core.storage.RecordingVault
import java.io.File
import java.time.Instant

public interface AudioCapturer {
    public suspend fun startRecording(file: File): AudioCaptureStartInfo

    public suspend fun stopRecording(): AudioCaptureStopInfo

    public suspend fun cancelRecording(): AudioCaptureStopInfo
}

public interface AudioCompressor {
    public suspend fun compressToM4a(
        sourceFile: File,
        destinationFile: File,
    )
}

public interface FocusDetector {
    public suspend fun currentFocus(): FocusContext
}

public interface TextInserter {
    public suspend fun insertText(text: String)
}

public interface ApiKeyProvider {
    public suspend fun currentApiKey(): String?
}

public interface ClockProvider {
    public fun now(): Instant

    public fun monotonicTimeSeconds(): Double
}

public class SystemClockProvider : ClockProvider {
    override fun now(): Instant = Instant.now()

    override fun monotonicTimeSeconds(): Double = System.nanoTime() / 1_000_000_000.0
}

public data class DictationCoordinatorDependencies(
    val vault: RecordingVault,
    val provider: TranscriptionProvider,
    val audioCapture: AudioCapturer,
    val audioCompressor: AudioCompressor? = null,
    val focusDetector: FocusDetector,
    val textInserter: TextInserter,
    val apiKeyProvider: ApiKeyProvider,
    val clock: ClockProvider = SystemClockProvider(),
    val retryPolicy: ProactiveRetryPolicy = ProactiveRetryPolicy(),
    val defaultRecordingFormat: AudioFormat = AudioFormat.WAV,
    val cancelSaveThresholdSeconds: Double = 2.0,
)
