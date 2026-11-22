package com.flowmingo.core.live

import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.ApiKeyProvider
import com.flowmingo.core.coordinator.AudioCapturer
import com.flowmingo.core.coordinator.DictationCoordinator
import com.flowmingo.core.coordinator.DictationCoordinatorDependencies
import com.flowmingo.core.coordinator.FocusDetector
import com.flowmingo.core.coordinator.TextInserter
import com.flowmingo.core.model.AudioCaptureStartInfo
import com.flowmingo.core.model.AudioCaptureStopInfo
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.FocusContext
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.provider.GeminiAudioProvider
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.storage.JdbcSQLiteRecordingVault
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import java.io.File
import java.net.HttpURLConnection
import java.net.URI
import java.nio.file.Files
import kotlin.system.exitProcess

private const val LIVE_TEST_PHRASE: String =
    "使用 Kotlin 開發 Flowmingo Android，先確認零遺失錄音架構。"

public fun main() {
    val exitCode =
        try {
            runBlocking {
                runLiveE2E()
            }
            0
        } catch (t: Throwable) {
            System.err.println("Live E2E failed: ${t.message}")
            1
        }
    if (exitCode != 0) {
        exitProcess(exitCode)
    }
}

private suspend fun runLiveE2E() {
    val apiKey = System.getenv("GEMINI_API_KEY")?.trim().orEmpty()
    require(apiKey.isNotEmpty()) {
        "GEMINI_API_KEY environment variable is required."
    }
    val targetModel =
        System.getenv("GEMINI_MODEL")?.trim().takeUnless { it.isNullOrEmpty() }
            ?: GeminiAudioProvider.DEFAULT_MODEL

    val rootDir = Files.createTempDirectory("flowmingo-android-live-e2e-").toFile()
    try {
        val prepared = prepareAudioSource(rootDir, System.getenv("FLOWMINGO_E2E_AUDIO"))
        val recordingsDir = File(rootDir, "recordings")
        val dbFile = File(rootDir, "flowmingo-live.sqlite")

        JdbcSQLiteRecordingVault(databaseFile = dbFile, recordingsDirectory = recordingsDir).use { vault ->
            vault.upsertDictionaryEntry(
                DictionaryEntry(term = "Flowmingo", hints = listOf("佛羅明哥", "flow mingo"), enabled = true),
            )
            vault.upsertDictionaryEntry(
                DictionaryEntry(term = "Kotlin", hints = listOf("考特林"), enabled = true),
            )

            val coordinator =
                DictationCoordinator(
                    dependencies =
                        DictationCoordinatorDependencies(
                            vault = vault,
                            provider =
                                GeminiAudioProvider(
                                    model = targetModel,
                                    httpClient = JvmUrlConnectionHttpClient(),
                                ),
                            audioCapture = StaticFileAudioCapturer(prepared.file),
                            audioCompressor = null,
                            focusDetector = StaticFocusDetector(),
                            textInserter = NoOpTextInserter(),
                            apiKeyProvider = StaticApiKeyProvider(apiKey),
                            defaultRecordingFormat = prepared.format,
                        ),
                )

            println("==> Model: $targetModel")
            println("==> Audio source: ${prepared.description} (${prepared.file.length()} bytes)")
            coordinator.startRecording()
            val result = coordinator.stopRecordingAndTranscribe()

            check(result.status == RecordingStatus.COMPLETED) {
                "Transcription did not complete " +
                    "(status=${result.status.rawValue}, kind=${result.errorKind?.rawValue}): ${result.errorMessage}"
            }

            val rawText = result.rawTranscript?.trim().orEmpty()
            val polishedText = result.polishedText?.trim().orEmpty()
            if (prepared.expectsSpokenText) {
                check(rawText.isNotEmpty() && polishedText.isNotEmpty()) {
                    "Gemini returned empty rawTranscript or polishedText for spoken audio."
                }
            }

            println("==> SUCCESS! Latency: ${result.latencyMs ?: -1} ms")
            println("==> Languages: ${result.detectedLanguages.joinToString(", ")}")
            println("==> Raw Transcript: $rawText")
            println("==> Polished Text:  $polishedText")
        }
    } finally {
        rootDir.deleteRecursively()
    }
}

private data class PreparedAudioSource(
    val file: File,
    val format: AudioFormat,
    val expectsSpokenText: Boolean,
    val description: String,
)

private fun prepareAudioSource(
    rootDir: File,
    customAudioPath: String?,
): PreparedAudioSource {
    val trimmedPath = customAudioPath?.trim().orEmpty()
    if (trimmedPath.isNotEmpty()) {
        val customFile = File(trimmedPath)
        require(customFile.exists() && customFile.isFile && customFile.length() > 0L) {
            "Audio file not found or empty: $trimmedPath"
        }
        val format =
            AudioFormat.fromRawValue(customFile.extension)
                ?: error("Unsupported audio format '.${customFile.extension}'. Use .wav, .m4a, or .caf.")
        return PreparedAudioSource(
            file = customFile,
            format = format,
            expectsSpokenText = true,
            description = "custom file ${customFile.name}",
        )
    }

    val wavFile = File(rootDir, "live-input.wav")
    if (trySynthesizeSpeechWav(wavFile)) {
        return PreparedAudioSource(
            file = wavFile,
            format = AudioFormat.WAV,
            expectsSpokenText = true,
            description = "synthesized TTS WAV",
        )
    }

    WavFileHelper.synthesizeSineWaveWav(
        file = wavFile,
        durationSeconds = 1.5,
        frequencyHz = 440.0,
    )
    return PreparedAudioSource(
        file = wavFile,
        format = AudioFormat.WAV,
        expectsSpokenText = false,
        description = "synthesized 16kHz mono PCM WAV tone",
    )
}

private fun trySynthesizeSpeechWav(outputFile: File): Boolean {
    val commands =
        listOf(
            listOf("say", "-v", "Meijia", "-o", outputFile.absolutePath, "--data-format=LEI16@16000", LIVE_TEST_PHRASE),
            listOf("espeak-ng", "-w", outputFile.absolutePath, "Testing Flowmingo Android dictation pipeline."),
            listOf("espeak", "-w", outputFile.absolutePath, "Testing Flowmingo Android dictation pipeline."),
        )
    for (command in commands) {
        runCatching { outputFile.delete() }
        val succeeded =
            runCatching {
                val process =
                    ProcessBuilder(command)
                        .redirectErrorStream(true)
                        .start()
                process.waitFor() == 0 && outputFile.exists() && outputFile.length() > WavFileHelper.HEADER_SIZE_BYTES
            }.getOrDefault(false)
        if (succeeded) {
            return true
        }
    }
    return false
}

private class JvmUrlConnectionHttpClient : HttpClientAdapter {
    override suspend fun send(request: HttpRequestData): HttpResponseData =
        withContext(Dispatchers.IO) {
            val connection = URI(request.url).toURL().openConnection() as HttpURLConnection
            try {
                connection.requestMethod = request.method
                val timeout = request.timeoutMillis.coerceIn(1_000L, Int.MAX_VALUE.toLong()).toInt()
                connection.connectTimeout = timeout
                connection.readTimeout = timeout
                for ((key, value) in request.headers) {
                    connection.setRequestProperty(key, value)
                }
                if (request.body.isNotEmpty()) {
                    connection.doOutput = true
                    connection.outputStream.use { out ->
                        out.write(request.body)
                        out.flush()
                    }
                }
                val statusCode = connection.responseCode
                val stream = if (statusCode in 200..299) connection.inputStream else connection.errorStream
                val responseBytes = stream?.use { it.readBytes() } ?: ByteArray(0)
                HttpResponseData(statusCode = statusCode, body = responseBytes)
            } finally {
                connection.disconnect()
            }
        }
}

private class StaticFileAudioCapturer(
    private val sourceFile: File,
) : AudioCapturer {
    private var activeFile: File? = null

    override suspend fun startRecording(file: File): AudioCaptureStartInfo {
        file.parentFile?.mkdirs()
        sourceFile.copyTo(file, overwrite = true)
        activeFile = file
        return AudioCaptureStartInfo(micDeviceName = "Live E2E Audio Input")
    }

    override suspend fun stopRecording(): AudioCaptureStopInfo {
        val target = activeFile ?: return AudioCaptureStopInfo(durationSeconds = 0.0, fileSizeBytes = 0L)
        activeFile = null
        val wavDuration = WavFileHelper.readWavInfo(target)?.durationSeconds ?: 2.0
        return AudioCaptureStopInfo(durationSeconds = wavDuration, fileSizeBytes = target.length())
    }

    override suspend fun cancelRecording(): AudioCaptureStopInfo = stopRecording()
}

private class StaticFocusDetector : FocusDetector {
    override suspend fun currentFocus(): FocusContext =
        FocusContext(isTextInputFocused = false, appBundleId = "com.flowmingo.live.e2e")
}

private class NoOpTextInserter : TextInserter {
    override suspend fun insertText(text: String) = Unit
}

private class StaticApiKeyProvider(
    private val apiKey: String,
) : ApiKeyProvider {
    override suspend fun currentApiKey(): String = apiKey
}
