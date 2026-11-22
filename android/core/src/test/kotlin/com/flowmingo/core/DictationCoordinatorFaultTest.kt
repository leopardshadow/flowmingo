package com.flowmingo.core.coordinator

import com.flowmingo.core.FakeApiKeyProvider
import com.flowmingo.core.FakeAudioCapturer
import com.flowmingo.core.FakeAudioCompressor
import com.flowmingo.core.FakeClock
import com.flowmingo.core.FakeFocusDetector
import com.flowmingo.core.FakeTextInserter
import com.flowmingo.core.FakeTranscriptionProvider
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DeliveryEvent
import com.flowmingo.core.model.FocusContext
import com.flowmingo.core.model.HUDState
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionError
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.retry.NetworkConnectivity
import com.flowmingo.core.storage.JdbcSQLiteRecordingVault
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.nio.file.Path
import java.util.concurrent.atomic.AtomicInteger

class DictationCoordinatorFaultTest {
    @TempDir
    lateinit var tempDir: Path

    private fun createVault(): JdbcSQLiteRecordingVault =
        JdbcSQLiteRecordingVault(
            databaseFile = tempDir.resolve("fault.sqlite").toFile(),
            recordingsDirectory = tempDir.resolve("recordings").toFile(),
        )

    @Test
    fun `startRecording capture failure deletes write-ahead row and resets HUD to Idle`() =
        runTest {
            createVault().use { vault ->
                val capturer = FakeAudioCapturer(startFailure = IllegalStateException("AudioRecord init failed"))
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = FakeTranscriptionProvider(),
                                audioCapture = capturer,
                                focusDetector = FakeFocusDetector(),
                                textInserter = FakeTextInserter(),
                                apiKeyProvider = FakeApiKeyProvider(),
                            ),
                    )

                assertThrows(IllegalStateException::class.java) {
                    kotlinx.coroutines.runBlocking {
                        coordinator.startRecording()
                    }
                }

                assertTrue(vault.fetchRecordings().isEmpty())
                assertNull(coordinator.activeRecordId)
                assertEquals(HUDState.Idle, coordinator.hudState)
            }
        }

    @Test
    fun `focus change mid-recording uses stop-time focus and notifies if focus shifts during upload`() =
        runTest {
            createVault().use { vault ->
                val focus = FakeFocusDetector(FocusContext(true, "com.app.initial"))
                val inserter = FakeTextInserter()
                val provider =
                    FakeTranscriptionProvider {
                        // User switches to another app while API upload is in flight
                        focus.context = FocusContext(true, "com.app.other")
                        TranscriptionResult("raw", "polished", listOf("zh-TW"), "gemini-flash", 80)
                    }
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture = FakeAudioCapturer(),
                                focusDetector = focus,
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                            ),
                    )

                coordinator.startRecording()
                // User switches to target app before stopping
                focus.context = FocusContext(true, "com.app.target")
                val completed = coordinator.stopRecordingAndTranscribe()

                assertEquals("com.app.target", completed.targetAppBundleId)
                assertTrue(inserter.insertedTexts.isEmpty())
                assertEquals(listOf(DeliveryEvent.ShowDelayedNotification(completed)), coordinator.deliveryEvents)
            }
        }

    @Test
    fun `background retry never clobbers active recording HUD and never blind-pastes`() =
        runTest {
            createVault().use { vault ->
                val clock = FakeClock()
                val inserter = FakeTextInserter()
                var failNext = true
                val provider =
                    FakeTranscriptionProvider {
                        if (failNext) {
                            throw TranscriptionError(TranscriptionErrorKind.NETWORK_OFFLINE, "No network")
                        }
                        TranscriptionResult("raw", "背景補送成功。", listOf("zh-TW"), "gemini-flash", 90)
                    }

                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture = FakeAudioCapturer(micDeviceName = "USB Mic"),
                                focusDetector = FakeFocusDetector(FocusContext(true, "com.line.android")),
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = clock,
                            ),
                    )

                // First recording fails offline -> RETRYING_SCHEDULED
                coordinator.startRecording()
                val failed = coordinator.stopRecordingAndTranscribe()
                assertEquals(RecordingStatus.RETRYING_SCHEDULED, failed.status)
                assertEquals(1, failed.retryCount)
                assertEquals(clock.now().plusSeconds(2), failed.nextRetryAt)

                // User starts a second recording while network recovers
                failNext = false
                val second = coordinator.startRecording()
                val expectedActiveHud = HUDState.Recording(second.id, "USB Mic", silentWarning = false)
                assertEquals(expectedActiveHud, coordinator.hudState)

                // Network transitions offline -> online and wakes retry in background!
                coordinator.handleConnectivityChange(NetworkConnectivity.OFFLINE)
                val recovered = coordinator.handleConnectivityChange(NetworkConnectivity.ONLINE)

                assertEquals(1, recovered.size)
                assertEquals(RecordingStatus.COMPLETED, recovered.single().status)
                assertEquals("背景補送成功。", recovered.single().polishedText)

                // Active recording HUD must NOT be clobbered, and background retry must NOT blind paste!
                assertEquals(expectedActiveHud, coordinator.hudState)
                assertEquals(second.id, coordinator.activeRecordId)
                assertTrue(inserter.insertedTexts.isEmpty())
                assertTrue(coordinator.deliveryEvents.last() is DeliveryEvent.ShowDelayedNotification)
            }
        }

    @Test
    fun `compression failure safely falls back to uploading wav and preserves original wav without tmp leftovers`() =
        runTest {
            createVault().use { vault ->
                val compressor = FakeAudioCompressor(shouldFail = true)
                val provider = FakeTranscriptionProvider()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture = FakeAudioCapturer(),
                                audioCompressor = compressor,
                                focusDetector = FakeFocusDetector(),
                                textInserter = FakeTextInserter(),
                                apiKeyProvider = FakeApiKeyProvider(),
                            ),
                    )

                val rec = coordinator.startRecording()
                val completed = coordinator.stopRecordingAndTranscribe()

                assertEquals(RecordingStatus.COMPLETED, completed.status)
                assertEquals(AudioFormat.WAV, completed.audioFormat)
                assertEquals(AudioFormat.WAV, provider.capturedRequests.single().audioFormat)
                assertTrue(vault.audioFile("${rec.id}.wav").exists())
                assertFalse(vault.audioFile("${rec.id}.tmp.m4a").exists())
            }
        }

    @Test
    fun `header-only wav on stop is marked failedActionRequired audioCorrupted and never uploaded`() =
        runTest {
            createVault().use { vault ->
                val provider = FakeTranscriptionProvider()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture = FakeAudioCapturer(writeHeaderOnlyWav = true),
                                focusDetector = FakeFocusDetector(),
                                textInserter = FakeTextInserter(),
                                apiKeyProvider = FakeApiKeyProvider(),
                            ),
                    )

                coordinator.startRecording()
                val result = coordinator.stopRecordingAndTranscribe()

                assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, result.status)
                assertEquals(TranscriptionErrorKind.AUDIO_CORRUPTED, result.errorKind)
                assertTrue(provider.capturedRequests.isEmpty())
                assertTrue(coordinator.hudState is HUDState.ActionRequired)
            }
        }

    @OptIn(ExperimentalCoroutinesApi::class)
    @Test
    fun `in-flight background retry releases mutex so recording, metering, watchdog reset, and cancel never block`() =
        runTest {
            createVault().use { vault ->
                val uploadStarted = CompletableDeferred<Unit>()
                val allowUploadFinish = CompletableDeferred<TranscriptionResult>()
                val uploadCalls = AtomicInteger(0)
                var failFirst = true

                val provider =
                    FakeTranscriptionProvider {
                        if (failFirst) {
                            failFirst = false
                            throw TranscriptionError(TranscriptionErrorKind.NETWORK_OFFLINE, "offline")
                        }
                        uploadCalls.incrementAndGet()
                        uploadStarted.complete(Unit)
                        allowUploadFinish.await()
                    }

                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture =
                                    FakeAudioCapturer(micDeviceName = "Default Mic", nextDurationSeconds = 1.0),
                                focusDetector = FakeFocusDetector(FocusContext(true, "com.slack.android")),
                                textInserter = FakeTextInserter(),
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = FakeClock(),
                            ),
                    )

                // Create an old recording scheduled for retry
                coordinator.startRecording()
                val oldRecord = coordinator.stopRecordingAndTranscribe()
                assertEquals(RecordingStatus.RETRYING_SCHEDULED, oldRecord.status)

                // Launch background retry that suspends on network I/O
                val retryDeferred = async { coordinator.retryRecording(oldRecord.id) }
                runCurrent()
                uploadStarted.await()

                // Concurrent duplicate retry for the SAME record ID must deduplicate without a second upload
                val dupDeferred = async { coordinator.retryRecording(oldRecord.id) }
                runCurrent()
                assertTrue(dupDeferred.isCompleted, "Duplicate retryRecording(sameId) must return immediately")
                assertEquals(1, uploadCalls.get())

                // While retry I/O is suspended, start/meter/watchdog-reset/cancel must NOT block!
                val startDeferred = async { coordinator.startRecording() }
                runCurrent()
                assertTrue(startDeferred.isCompleted, "startRecording must not block behind in-flight retry upload")
                val activeRec = startDeferred.await()

                val meterDeferred = async { coordinator.ingestAudioLevel(FloatArray(160) { 0f }, 1.0) }
                runCurrent()
                assertTrue(meterDeferred.isCompleted, "ingestAudioLevel must not block behind in-flight retry upload")

                val resetDeferred = async { coordinator.resetSilentWatchdog("USB Mic") }
                runCurrent()
                assertTrue(
                    resetDeferred.isCompleted,
                    "resetSilentWatchdog must not block behind in-flight retry upload",
                )
                assertEquals(
                    HUDState.Recording(activeRec.id, "USB Mic", silentWarning = false),
                    coordinator.hudState,
                )

                // Complete background retry while active recording is running -> HUD must stay Recording!
                allowUploadFinish.complete(
                    TranscriptionResult("背景原稿", "背景補送完成。", listOf("zh-TW"), "gemini-flash", 120),
                )
                runCurrent()
                val retried = retryDeferred.await()
                assertEquals(RecordingStatus.COMPLETED, retried.status)
                assertEquals(
                    HUDState.Recording(activeRec.id, "USB Mic", silentWarning = false),
                    coordinator.hudState,
                )

                // Now cancel the active recording cleanly
                val cancelDeferred = async { coordinator.cancelRecording() }
                runCurrent()
                assertTrue(cancelDeferred.isCompleted, "cancelRecording must complete without blocking")
                assertEquals(HUDState.Idle, coordinator.hudState)
            }
        }
}
