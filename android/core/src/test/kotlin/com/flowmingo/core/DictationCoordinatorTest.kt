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
import com.flowmingo.core.storage.JdbcSQLiteRecordingVault
import kotlinx.coroutines.test.runTest
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.nio.file.Path

class DictationCoordinatorTest {
    @TempDir
    lateinit var tempDir: Path

    private fun createVault(): JdbcSQLiteRecordingVault =
        JdbcSQLiteRecordingVault(
            databaseFile = tempDir.resolve("coordinator.sqlite").toFile(),
            recordingsDirectory = tempDir.resolve("recordings").toFile(),
        )

    @Test
    fun `happy path compresses wav to tmp m4a before upload, writes DB first, swaps wav to m4a, and pastes`() =
        runTest {
            createVault().use { vault ->
                val capturer = FakeAudioCapturer(nextDurationSeconds = 2.5)
                val compressor = FakeAudioCompressor()
                val focus = FakeFocusDetector(FocusContext(true, "com.slack.android"))
                val inserter = FakeTextInserter()
                val provider = FakeTranscriptionProvider()
                val clock = FakeClock()
                val hudHistory = mutableListOf<HUDState>()

                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = provider,
                                audioCapture = capturer,
                                audioCompressor = compressor,
                                focusDetector = focus,
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = clock,
                            ),
                        onHudStateChange = { hudHistory.add(it) },
                    )

                val started = coordinator.startRecording()
                assertEquals(RecordingStatus.RECORDING, started.status)
                assertEquals(AudioFormat.WAV, started.audioFormat)
                assertTrue(coordinator.hudState is HUDState.Recording)

                val completed = coordinator.stopRecordingAndTranscribe()
                assertEquals(RecordingStatus.COMPLETED, completed.status)
                assertEquals("測試一下 Flowmingo。", completed.polishedText)
                assertEquals("呃 測試一下 Flowmingo", completed.rawTranscript)
                assertEquals(AudioFormat.M4A, completed.audioFormat)
                assertEquals("${started.id}.m4a", completed.audioRelativePath)

                // Pre-upload compression sent M4A to provider, swapped to final .m4a, deleted .wav, no .tmp.m4a left
                assertEquals(1, compressor.compressCalls)
                assertEquals(AudioFormat.M4A, provider.capturedRequests.single().audioFormat)
                assertTrue(vault.audioFile("${started.id}.m4a").exists())
                assertFalse(vault.audioFile("${started.id}.wav").exists())
                assertFalse(vault.audioFile("${started.id}.tmp.m4a").exists())

                // Text pasted and event emitted
                assertEquals(listOf("測試一下 Flowmingo。"), inserter.insertedTexts)
                assertEquals(listOf(DeliveryEvent.Pasted(completed)), coordinator.deliveryEvents)
                assertEquals(HUDState.Completed(started.id), coordinator.hudState)
                assertTrue(hudHistory.any { it is HUDState.Transcribing })
            }
        }

    @Test
    fun `no focused input emits ShowCopyPopup instead of blind paste`() =
        runTest {
            createVault().use { vault ->
                val inserter = FakeTextInserter()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = FakeTranscriptionProvider(),
                                audioCapture = FakeAudioCapturer(),
                                focusDetector = FakeFocusDetector(FocusContext(isTextInputFocused = false)),
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = FakeClock(),
                            ),
                    )

                coordinator.startRecording()
                val completed = coordinator.stopRecordingAndTranscribe()

                assertTrue(inserter.insertedTexts.isEmpty())
                assertEquals(listOf(DeliveryEvent.ShowCopyPopup(completed)), coordinator.deliveryEvents)
            }
        }

    @Test
    fun `cancel under 2s discards record and audio while cancel at or over 2s saves for later`() =
        runTest {
            createVault().use { vault ->
                val capturer = FakeAudioCapturer(nextDurationSeconds = 1.99)
                val inserter = FakeTextInserter()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = FakeTranscriptionProvider(),
                                audioCapture = capturer,
                                focusDetector = FakeFocusDetector(),
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = FakeClock(),
                            ),
                    )

                // < 2.0s -> discard
                val shortRec = coordinator.startRecording()
                coordinator.cancelRecording()
                assertNull(vault.fetchRecording(shortRec.id))
                assertFalse(vault.audioFile("${shortRec.id}.wav").exists())
                assertEquals(HUDState.Idle, coordinator.hudState)
                assertEquals(DeliveryEvent.CancelledDiscarded, coordinator.deliveryEvents.last())

                // >= 2.0s -> save as CANCELLED_SAVED
                capturer.nextDurationSeconds = 2.0
                val longRec = coordinator.startRecording()
                coordinator.cancelRecording()
                val saved = vault.fetchRecording(longRec.id)
                assertEquals(RecordingStatus.CANCELLED_SAVED, saved?.status)
                assertTrue(vault.audioFile("${longRec.id}.wav").exists())
                assertEquals(HUDState.Idle, coordinator.hudState)
                assertTrue(coordinator.deliveryEvents.last() is DeliveryEvent.CancelledSaved)

                // User taps "Transcribe" on cancelled recording -> completes as delayed notification (no blind paste)
                val transcribed = coordinator.transcribeCancelled(longRec.id)
                assertEquals(RecordingStatus.COMPLETED, transcribed.status)
                assertEquals("測試一下 Flowmingo。", transcribed.polishedText)
                assertTrue(inserter.insertedTexts.isEmpty())
                assertTrue(coordinator.deliveryEvents.last() is DeliveryEvent.ShowDelayedNotification)
            }
        }

    @Test
    fun `ingestAudioLevel triggers silent warning after 3s and resetSilentWatchdog clears warning with new mic name`() =
        runTest {
            createVault().use { vault ->
                val hudStates = mutableListOf<HUDState>()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = FakeTranscriptionProvider(),
                                audioCapture = FakeAudioCapturer(micDeviceName = "Default Mic"),
                                focusDetector = FakeFocusDetector(),
                                textInserter = FakeTextInserter(),
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = FakeClock(),
                            ),
                        onHudStateChange = { hudStates.add(it) },
                    )

                val rec = coordinator.startRecording()
                val silent = FloatArray(160) { 0f }

                coordinator.ingestAudioLevel(silent, timestampSeconds = 1.0)
                assertEquals(
                    HUDState.Recording(rec.id, "Default Mic", silentWarning = false),
                    coordinator.hudState,
                )

                val snap = coordinator.ingestAudioLevel(silent, timestampSeconds = 4.1)
                assertTrue(snap.isSilentWarningActive)
                assertEquals(
                    HUDState.Recording(rec.id, "Default Mic", silentWarning = true),
                    coordinator.hudState,
                )

                // Live mic switch resets watchdog with fresh 3s grace period AND persists micDeviceName in vault
                coordinator.resetSilentWatchdog("Bluetooth Headset")
                assertEquals(
                    HUDState.Recording(rec.id, "Bluetooth Headset", silentWarning = false),
                    coordinator.hudState,
                )
                assertEquals("Bluetooth Headset", vault.fetchRecording(rec.id)?.micDeviceName)

                val freshSnap = coordinator.ingestAudioLevel(silent, timestampSeconds = 5.0)
                assertFalse(freshSnap.isSilentWarningActive)
                assertEquals(
                    HUDState.Recording(rec.id, "Bluetooth Headset", silentWarning = false),
                    coordinator.hudState,
                )

                val completed = coordinator.stopRecordingAndTranscribe()
                assertEquals("Bluetooth Headset", completed.micDeviceName)
                assertEquals("Bluetooth Headset", vault.fetchRecording(rec.id)?.micDeviceName)
            }
        }
}
