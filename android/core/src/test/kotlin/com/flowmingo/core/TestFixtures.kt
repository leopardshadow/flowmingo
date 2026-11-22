package com.flowmingo.core

import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.ApiKeyProvider
import com.flowmingo.core.coordinator.AudioCapturer
import com.flowmingo.core.coordinator.AudioCompressor
import com.flowmingo.core.coordinator.ClockProvider
import com.flowmingo.core.coordinator.FocusDetector
import com.flowmingo.core.coordinator.TextInserter
import com.flowmingo.core.model.AudioCaptureStartInfo
import com.flowmingo.core.model.AudioCaptureStopInfo
import com.flowmingo.core.model.FocusContext
import com.flowmingo.core.model.TranscriptionRequest
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.provider.TranscriptionProvider
import java.io.File
import java.time.Instant

class FakeClock(
    var current: Instant = Instant.parse("2026-11-21T12:00:00Z"),
    var monotonic: Double = 100.0,
) : ClockProvider {
    override fun now(): Instant = current

    override fun monotonicTimeSeconds(): Double = monotonic

    fun advanceSeconds(seconds: Double) {
        current = current.plusMillis((seconds * 1000.0).toLong())
        monotonic += seconds
    }
}

class FakeAudioCapturer(
    var micDeviceName: String? = "Pixel Built-in Mic",
    var nextDurationSeconds: Double = 3.0,
    var writeAudioBytes: Boolean = true,
    var writeHeaderOnlyWav: Boolean = false,
    var startFailure: Throwable? = null,
) : AudioCapturer {
    private var currentFile: File? = null

    override suspend fun startRecording(file: File): AudioCaptureStartInfo {
        startFailure?.let { throw it }
        currentFile = file
        file.parentFile?.mkdirs()
        if (writeHeaderOnlyWav) {
            file.outputStream().use { WavFileHelper.writePlaceholderHeader(it) }
        } else if (writeAudioBytes) {
            WavFileHelper.synthesizeSineWaveWav(file, durationSeconds = maxOf(0.1, nextDurationSeconds))
        } else {
            file.writeBytes(ByteArray(0))
        }
        return AudioCaptureStartInfo(micDeviceName = micDeviceName)
    }

    override suspend fun stopRecording(): AudioCaptureStopInfo {
        val file = currentFile
        currentFile = null
        return AudioCaptureStopInfo(
            durationSeconds = nextDurationSeconds,
            fileSizeBytes = file?.length() ?: 0L,
        )
    }

    override suspend fun cancelRecording(): AudioCaptureStopInfo = stopRecording()
}

class FakeAudioCompressor(
    var shouldFail: Boolean = false,
    var writeEmptyOutput: Boolean = false,
) : AudioCompressor {
    var compressCalls: Int = 0
        private set

    override suspend fun compressToM4a(
        sourceFile: File,
        destinationFile: File,
    ) {
        compressCalls += 1
        if (shouldFail) {
            throw IllegalStateException("MediaCodec encoder failed")
        }
        destinationFile.parentFile?.mkdirs()
        if (writeEmptyOutput) {
            destinationFile.writeBytes(ByteArray(0))
        } else {
            destinationFile.writeBytes("compressed-m4a-payload-${sourceFile.name}".toByteArray())
        }
    }
}

class FakeFocusDetector(
    var context: FocusContext = FocusContext(isTextInputFocused = true, appBundleId = "com.slack.android"),
) : FocusDetector {
    override suspend fun currentFocus(): FocusContext = context
}

class FakeTextInserter(
    var shouldFail: Boolean = false,
) : TextInserter {
    val insertedTexts: MutableList<String> = mutableListOf()

    override suspend fun insertText(text: String) {
        if (shouldFail) {
            throw IllegalStateException("InputConnection commitText failed")
        }
        insertedTexts.add(text)
    }
}

class FakeApiKeyProvider(
    var apiKey: String? = "test-gemini-api-key",
) : ApiKeyProvider {
    override suspend fun currentApiKey(): String? = apiKey
}

class FakeTranscriptionProvider(
    var handler: suspend (TranscriptionRequest) -> TranscriptionResult = {
        TranscriptionResult(
            rawTranscript = "呃 測試一下 Flowmingo",
            polishedText = "測試一下 Flowmingo。",
            detectedLanguages = listOf("zh-TW", "en"),
            providerId = "gemini-flash",
            latencyMs = 150,
        )
    },
) : TranscriptionProvider {
    override val providerId: String = "gemini-flash"
    val capturedRequests: MutableList<TranscriptionRequest> = mutableListOf()

    override suspend fun transcribe(request: TranscriptionRequest): TranscriptionResult {
        capturedRequests.add(request)
        return handler(request)
    }
}
