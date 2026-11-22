package com.flowmingo.android

import android.app.Application
import androidx.test.core.app.ApplicationProvider
import com.flowmingo.android.data.AndroidSQLiteRecordingVault
import com.flowmingo.android.ime.ImeBridge
import com.flowmingo.android.ime.ImeConnectionHandle
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.ApiKeyProvider
import com.flowmingo.core.coordinator.AudioCapturer
import com.flowmingo.core.coordinator.ClockProvider
import com.flowmingo.core.coordinator.DictationCoordinator
import com.flowmingo.core.coordinator.DictationCoordinatorDependencies
import com.flowmingo.core.model.AudioCaptureStartInfo
import com.flowmingo.core.model.AudioCaptureStopInfo
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DeliveryEvent
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.provider.GeminiAudioProvider
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.retry.NetworkConnectivity
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.io.FileOutputStream
import java.net.UnknownHostException
import java.nio.file.Files
import java.time.Instant

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = Application::class)
public class AndroidAppFlowE2ETest {
    private lateinit var tempDir: File
    private lateinit var dbFile: File
    private lateinit var recordingsDir: File
    private lateinit var vault: AndroidSQLiteRecordingVault
    private lateinit var imeBridge: ImeBridge
    private lateinit var fakeClock: MutableClock

    @Before
    public fun setUp() {
        val context = ApplicationProvider.getApplicationContext<Application>()
        tempDir = Files.createTempDirectory("flowmingo-android-flow-e2e-").toFile()
        dbFile = File(tempDir, "vault/flowmingo.sqlite")
        recordingsDir = File(tempDir, "recordings")
        vault =
            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            )
        imeBridge = ImeBridge()
        fakeClock = MutableClock(Instant.parse("2026-11-22T03:00:00Z"))
    }

    @After
    public fun tearDown() {
        vault.close()
        tempDir.deleteRecursively()
    }

    @Test
    public fun connectedImeCommitsPolishedTextImmediately() =
        runBlocking {
            val committedTexts = mutableListOf<String>()
            imeBridge.attach(
                FakeImeHandle(
                    targetPackageName = "jp.naver.line.android",
                    connected = true,
                    onCommit = { committedTexts.add(it) },
                ),
            )

            val httpClient =
                ScriptedHttpClient(
                    listOf {
                        geminiSuccessResponse(
                            raw = "呃 我等等五點到公司",
                            polished = "我稍後 5 點到公司。",
                        )
                    },
                )
            val coordinator = createCoordinator(httpClient)

            coordinator.startRecording()
            val completed = coordinator.stopRecordingAndTranscribe()

            assertEquals(RecordingStatus.COMPLETED, completed.status)
            assertEquals("我稍後 5 點到公司。", completed.polishedText)
            assertEquals(listOf("我稍後 5 點到公司。"), committedTexts)
            assertTrue(coordinator.deliveryEvents.last() is DeliveryEvent.Pasted)
            assertEquals(RecordingStatus.COMPLETED, vault.fetchRecording(completed.id)?.status)
        }

    @Test
    public fun disconnectedImeEmitsShowCopyPopupWithoutBlindCommit() =
        runBlocking {
            imeBridge.detach()

            val httpClient =
                ScriptedHttpClient(
                    listOf {
                        geminiSuccessResponse(
                            raw = "明天開會改到四點",
                            polished = "明天會議改至 4 點。",
                        )
                    },
                )
            val coordinator = createCoordinator(httpClient)

            coordinator.startRecording()
            val completed = coordinator.stopRecordingAndTranscribe()

            assertEquals(RecordingStatus.COMPLETED, completed.status)
            val event = coordinator.deliveryEvents.last()
            assertTrue(event is DeliveryEvent.ShowCopyPopup)
            assertEquals("明天會議改至 4 點。", (event as DeliveryEvent.ShowCopyPopup).record.polishedText)
        }

    @Test
    public fun offlineToOnlineRetryNeverBlindCommitsEvenWhenImeReconnects() =
        runBlocking {
            val committedTexts = mutableListOf<String>()
            val imeHandle =
                FakeImeHandle(
                    targetPackageName = "com.slack",
                    connected = true,
                    onCommit = { committedTexts.add(it) },
                )
            imeBridge.attach(imeHandle)

            val httpClient =
                ScriptedHttpClient(
                    listOf(
                        { throw UnknownHostException("No internet connection") },
                        {
                            geminiSuccessResponse(
                                raw = "斷網重試測試成功",
                                polished = "斷網重試測試成功。",
                            )
                        },
                    ),
                )
            val coordinator = createCoordinator(httpClient)

            coordinator.handleConnectivityChange(NetworkConnectivity.OFFLINE)
            coordinator.startRecording()
            val scheduled = coordinator.stopRecordingAndTranscribe()
            assertEquals(RecordingStatus.RETRYING_SCHEDULED, scheduled.status)
            assertTrue(committedTexts.isEmpty())

            // Even with IME actively focused in another app, delayed retry MUST NOT blind-commit.
            val retried = coordinator.handleConnectivityChange(NetworkConnectivity.ONLINE)
            assertEquals(1, retried.size)
            assertEquals(RecordingStatus.COMPLETED, retried.first().status)
            assertEquals("斷網重試測試成功。", retried.first().polishedText)
            assertTrue("Delayed retry must never call commitText", committedTexts.isEmpty())
            assertTrue(coordinator.deliveryEvents.last() is DeliveryEvent.ShowDelayedNotification)
        }

    @Test
    public fun crashRecoveryAcrossVaultRestartRepairsWavAndTranscribesOnRetry() =
        runBlocking {
            val crashedFile = vault.audioFile("mid-crash-rec.wav")
            FileOutputStream(crashedFile).use { out ->
                WavFileHelper.writePlaceholderHeader(out)
                out.write(ByteArray(32_000) { 0x11 })
            }
            vault.insertRecording(
                RecordingRecord(
                    id = "mid-crash-rec",
                    status = RecordingStatus.RECORDING,
                    audioRelativePath = crashedFile.name,
                    audioFormat = AudioFormat.WAV,
                ),
            )
            vault.close()

            // Reopen a fresh AndroidSQLiteRecordingVault simulating app cold start after kill -9.
            val context = ApplicationProvider.getApplicationContext<Application>()
            vault =
                AndroidSQLiteRecordingVault(
                    context = context,
                    databaseFile = dbFile,
                    recordingsDirectory = recordingsDir,
                    ioDispatcher = Dispatchers.Unconfined,
                )

            val httpClient =
                ScriptedHttpClient(
                    listOf {
                        geminiSuccessResponse(
                            raw = "崩潰救援音檔成功轉錄",
                            polished = "崩潰救援音檔已成功轉錄。",
                        )
                    },
                )
            val coordinator = createCoordinator(httpClient)

            val report = coordinator.bootstrap()
            assertEquals(listOf("mid-crash-rec"), report.rescuedRecordingIds)

            val retried = coordinator.processDueRetries()
            assertEquals(1, retried.size)
            assertEquals(RecordingStatus.COMPLETED, retried.first().status)
            assertEquals("崩潰救援音檔已成功轉錄。", retried.first().polishedText)
        }

    private fun createCoordinator(httpClient: HttpClientAdapter): DictationCoordinator =
        DictationCoordinator(
            dependencies =
                DictationCoordinatorDependencies(
                    vault = vault,
                    provider = GeminiAudioProvider(httpClient = httpClient),
                    audioCapture = SyntheticWavCapturer(),
                    audioCompressor = null,
                    focusDetector = imeBridge,
                    textInserter = imeBridge,
                    apiKeyProvider =
                        object : ApiKeyProvider {
                            override suspend fun currentApiKey(): String = "test-gemini-key"
                        },
                    clock = fakeClock,
                ),
        )

    private fun geminiSuccessResponse(
        raw: String,
        polished: String,
    ): HttpResponseData {
        val innerJson =
            """{"raw_transcript":"$raw","polished_text":"$polished","detected_languages":["zh-TW"]}"""
                .replace("\"", "\\\"")
        val envelope = """{"candidates":[{"content":{"parts":[{"text":"$innerJson"}]}}]}"""
        return HttpResponseData(statusCode = 200, body = envelope.toByteArray(Charsets.UTF_8))
    }

    private class FakeImeHandle(
        override val targetPackageName: String?,
        private val connected: Boolean,
        private val onCommit: (String) -> Unit,
    ) : ImeConnectionHandle {
        override fun isConnected(): Boolean = connected

        override fun commitText(text: String): Boolean {
            if (!connected) {
                return false
            }
            onCommit(text)
            return true
        }
    }

    private class ScriptedHttpClient(
        private val handlers: List<() -> HttpResponseData>,
    ) : HttpClientAdapter {
        private var index: Int = 0

        override suspend fun send(request: HttpRequestData): HttpResponseData {
            val handler = handlers[minOf(index, handlers.lastIndex)]
            index++
            return handler()
        }
    }

    private class SyntheticWavCapturer : AudioCapturer {
        private var currentFile: File? = null

        override suspend fun startRecording(file: File): AudioCaptureStartInfo {
            currentFile = file
            WavFileHelper.synthesizeSineWaveWav(file, durationSeconds = 1.0)
            return AudioCaptureStartInfo(micDeviceName = "Robolectric Mic")
        }

        override suspend fun stopRecording(): AudioCaptureStopInfo {
            val file = currentFile ?: return AudioCaptureStopInfo(0.0, 0L)
            currentFile = null
            return AudioCaptureStopInfo(durationSeconds = 1.0, fileSizeBytes = file.length())
        }

        override suspend fun cancelRecording(): AudioCaptureStopInfo = stopRecording()
    }

    private class MutableClock(
        private var current: Instant,
    ) : ClockProvider {
        private var monoSeconds: Double = 0.0

        override fun now(): Instant = current

        override fun monotonicTimeSeconds(): Double = monoSeconds
    }
}
