package com.flowmingo.core

import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.DictationCoordinator
import com.flowmingo.core.coordinator.DictationCoordinatorDependencies
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DeliveryEvent
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.FocusContext
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionError
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.provider.GeminiAudioProvider
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.retry.NetworkConnectivity
import com.flowmingo.core.storage.JdbcSQLiteRecordingVault
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.io.FileOutputStream
import java.nio.file.Path
import java.util.UUID

class EndToEndPipelineTest {
    @TempDir
    lateinit var tempDir: Path

    private val json = Json { ignoreUnknownKeys = true }

    @Test
    fun `wire-level Gemini E2E sends personal dictionary and skips thought part end-to-end`() =
        runTest {
            val dbFile = tempDir.resolve("wire.sqlite").toFile()
            val recordingsDir = tempDir.resolve("wire_recordings").toFile()
            val capturedWireRequests = mutableListOf<HttpRequestData>()

            val httpClient =
                object : HttpClientAdapter {
                    override suspend fun send(request: HttpRequestData): HttpResponseData {
                        capturedWireRequests.add(request)
                        val body =
                            """
                            {
                              "candidates": [
                                {
                                  "content": {
                                    "parts": [
                                      { "thought": true, "text": "Checking personal dictionary..." },
                                      {
                                        "text": "{\"raw_transcript\":\"那個 幫我打開 佛羅明哥\",\"polished_text\":\"幫我打開 Flowmingo。\",\"detected_languages\":[\"zh-TW\",\"en\"]}"
                                      }
                                    ]
                                  }
                                }
                              ]
                            }
                            """.trimIndent()
                        return HttpResponseData(200, body.toByteArray())
                    }
                }

            JdbcSQLiteRecordingVault(dbFile, recordingsDir).use { vault ->
                vault.upsertDictionaryEntry(
                    DictionaryEntry(
                        term = "Flowmingo",
                        hints = listOf("佛羅明哥"),
                        note = "語音輸入工具",
                        enabled = true,
                    ),
                )

                val inserter = FakeTextInserter()
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault,
                                provider = GeminiAudioProvider(httpClient = httpClient),
                                audioCapture = FakeAudioCapturer(nextDurationSeconds = 2.4),
                                audioCompressor = FakeAudioCompressor(),
                                focusDetector = FakeFocusDetector(FocusContext(true, "com.whatsapp")),
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider("live-wire-key"),
                                clock = FakeClock(),
                            ),
                    )

                coordinator.startRecording()
                val completed = coordinator.stopRecordingAndTranscribe()

                assertEquals(RecordingStatus.COMPLETED, completed.status)
                assertEquals("幫我打開 Flowmingo。", completed.polishedText)
                assertEquals("那個 幫我打開 佛羅明哥", completed.rawTranscript)
                assertEquals(listOf("zh-TW", "en"), completed.detectedLanguages)
                assertEquals(listOf("幫我打開 Flowmingo。"), inserter.insertedTexts)

                // Verify actual wire payload
                val wireRequest = capturedWireRequests.single()
                assertEquals("live-wire-key", wireRequest.headers["x-goog-api-key"])
                val payload = json.parseToJsonElement(String(wireRequest.body, Charsets.UTF_8)).jsonObject
                val systemText =
                    payload["systemInstruction"]
                        ?.jsonObject
                        ?.get("parts")
                        ?.jsonArray
                        ?.get(0)
                        ?.jsonObject
                        ?.get("text")
                        ?.jsonPrimitive
                        ?.content
                assertNotNull(systemText)
                assertTrue(systemText?.contains("- Flowmingo (hints: 佛羅明哥) [note: 語音輸入工具]") == true)

                val mimeType =
                    payload["contents"]
                        ?.jsonArray
                        ?.get(0)
                        ?.jsonObject
                        ?.get("parts")
                        ?.jsonArray
                        ?.get(0)
                        ?.jsonObject
                        ?.get("inlineData")
                        ?.jsonObject
                        ?.get("mimeType")
                        ?.jsonPrimitive
                        ?.content
                assertEquals("audio/mp4", mimeType)
            }
        }

    @Test
    fun `process-restart close-and-reopen SQLite crash recovery repairs WAV and delivers on network reconnect`() =
        runTest {
            val dbFile = tempDir.resolve("restart.sqlite").toFile()
            val recordingsDir = tempDir.resolve("restart_recordings").toFile()
            val crashedRecordId = UUID.randomUUID().toString()
            val orphanUuid = UUID.randomUUID().toString()

            // Session 1: Simulate app crash mid-recording (unfinalized WAV + DB row stuck in RECORDING)
            JdbcSQLiteRecordingVault(dbFile, recordingsDir).use { vault1 ->
                val wavFile = vault1.audioFile("$crashedRecordId.wav")
                FileOutputStream(wavFile).use { out ->
                    WavFileHelper.writePlaceholderHeader(out)
                    out.write(ByteArray(48_000) { (it % 100).toByte() }) // 1.5s PCM
                }
                vault1.insertRecording(
                    RecordingRecord(
                        id = crashedRecordId,
                        status = RecordingStatus.RECORDING,
                        audioRelativePath = "$crashedRecordId.wav",
                        audioFormat = AudioFormat.WAV,
                    ),
                )

                // Also drop an orphan WAV file that was never inserted into SQLite
                val orphanFile = vault1.audioFile("$orphanUuid.wav")
                FileOutputStream(orphanFile).use { out ->
                    WavFileHelper.writePlaceholderHeader(out)
                    out.write(ByteArray(32_000) { 33 }) // 1.0s PCM
                }
            } // Connection closed -> simulates full process death

            // Session 2: Fresh vault & coordinator reopen SQLite after restart
            JdbcSQLiteRecordingVault(dbFile, recordingsDir).use { vault2 ->
                val inserter = FakeTextInserter()
                val provider =
                    FakeTranscriptionProvider {
                        TranscriptionResult("重啟救援逐字稿", "重啟救援完成。", listOf("zh-TW"), "gemini-flash", 70)
                    }
                val coordinator =
                    DictationCoordinator(
                        dependencies =
                            DictationCoordinatorDependencies(
                                vault = vault2,
                                provider = provider,
                                audioCapture = FakeAudioCapturer(),
                                audioCompressor = FakeAudioCompressor(),
                                focusDetector = FakeFocusDetector(FocusContext(true, "com.notes")),
                                textInserter = inserter,
                                apiKeyProvider = FakeApiKeyProvider(),
                                clock = FakeClock(),
                            ),
                    )

                val report = coordinator.bootstrap()
                assertEquals(listOf(crashedRecordId), report.rescuedRecordingIds)
                assertEquals(1, report.orphanRecordingIds.size)

                // Verify WAV header was repaired before transcription
                val repairedWav = WavFileHelper.readWavInfo(vault2.audioFile("$crashedRecordId.wav"))
                assertEquals(48_000L, repairedWav?.dataSizeBytes)

                // Simulate network reconnect waking both rescued recordings
                coordinator.handleConnectivityChange(NetworkConnectivity.OFFLINE)
                val recovered = coordinator.handleConnectivityChange(NetworkConnectivity.ONLINE)
                assertEquals(2, recovered.size)
                assertTrue(recovered.all { it.status == RecordingStatus.COMPLETED })
                assertTrue(recovered.all { it.audioFormat == AudioFormat.M4A })

                // Background recovery never blind-pastes
                assertTrue(inserter.insertedTexts.isEmpty())
                assertEquals(2, coordinator.deliveryEvents.count { it is DeliveryEvent.ShowDelayedNotification })
            }
        }

    @Test
    fun `200-iteration Zero Audio Loss mixed stress E2E preserves every recording with zero tmp leftovers`() =
        runTest {
            val dbFile = tempDir.resolve("stress.sqlite").toFile()
            val recordingsDir = tempDir.resolve("stress_recordings").toFile()
            val clock = FakeClock()
            val capturer = FakeAudioCapturer()
            val compressor = FakeAudioCompressor()
            val focus = FakeFocusDetector()
            val inserter = FakeTextInserter()

            var mode = 0
            val provider =
                FakeTranscriptionProvider {
                    when (mode) {
                        1 -> throw TranscriptionError(TranscriptionErrorKind.NETWORK_OFFLINE, "offline")
                        2 -> throw TranscriptionError(TranscriptionErrorKind.SERVER_ERROR, "503")
                        3 -> throw TranscriptionError(TranscriptionErrorKind.AUTH_INVALID, "invalid key", 401)
                        else -> TranscriptionResult("raw-$mode", "polished-$mode", listOf("zh-TW"), "gemini-flash", 25)
                    }
                }

            var expectedSurvivingRecords = 0
            var expectedCancelledDiscarded = 0

            JdbcSQLiteRecordingVault(dbFile, recordingsDir).use { vault ->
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
                    )

                for (i in 0 until 200) {
                    clock.advanceSeconds(1.0)
                    when (i % 10) {
                        0, 1, 2 -> {
                            // Normal success with compression
                            mode = 0
                            compressor.shouldFail = false
                            capturer.nextDurationSeconds = 2.5
                            focus.context = FocusContext(isTextInputFocused = (i % 2 == 0), appBundleId = "app.$i")
                            coordinator.startRecording()
                            val r = coordinator.stopRecordingAndTranscribe()
                            assertEquals(RecordingStatus.COMPLETED, r.status)
                            expectedSurvivingRecords += 1
                        }
                        3 -> {
                            // Compression failure -> safe WAV fallback success
                            mode = 0
                            compressor.shouldFail = true
                            capturer.nextDurationSeconds = 2.2
                            coordinator.startRecording()
                            val r = coordinator.stopRecordingAndTranscribe()
                            assertEquals(RecordingStatus.COMPLETED, r.status)
                            assertEquals(AudioFormat.WAV, r.audioFormat)
                            expectedSurvivingRecords += 1
                        }
                        4 -> {
                            // Short cancel (< 2.0s) -> discarded cleanly
                            capturer.nextDurationSeconds = 0.8
                            coordinator.startRecording()
                            coordinator.cancelRecording()
                            expectedCancelledDiscarded += 1
                        }
                        5 -> {
                            // Long cancel (>= 2.0s) -> saved on disk & DB
                            capturer.nextDurationSeconds = 3.1
                            coordinator.startRecording()
                            coordinator.cancelRecording()
                            expectedSurvivingRecords += 1
                        }
                        6 -> {
                            // Offline failure -> scheduled for retry
                            mode = 1
                            compressor.shouldFail = false
                            capturer.nextDurationSeconds = 2.0
                            coordinator.startRecording()
                            val r = coordinator.stopRecordingAndTranscribe()
                            assertEquals(RecordingStatus.RETRYING_SCHEDULED, r.status)
                            expectedSurvivingRecords += 1
                        }
                        7 -> {
                            // Server 503 failure -> scheduled for retry
                            mode = 2
                            compressor.shouldFail = false
                            capturer.nextDurationSeconds = 2.0
                            coordinator.startRecording()
                            val r = coordinator.stopRecordingAndTranscribe()
                            assertEquals(RecordingStatus.RETRYING_SCHEDULED, r.status)
                            expectedSurvivingRecords += 1
                        }
                        8 -> {
                            // Auth invalid -> FAILED_ACTION_REQUIRED (audio still preserved!)
                            mode = 3
                            compressor.shouldFail = false
                            capturer.nextDurationSeconds = 2.0
                            coordinator.startRecording()
                            val r = coordinator.stopRecordingAndTranscribe()
                            assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, r.status)
                            expectedSurvivingRecords += 1
                        }
                        9 -> {
                            // Periodic due retry wake-up with online provider
                            mode = 0
                            compressor.shouldFail = false
                            clock.advanceSeconds(65.0)
                            coordinator.processDueRetries()
                        }
                    }
                }

                // Final sweep: recover all remaining retrying records
                mode = 0
                compressor.shouldFail = false
                coordinator.handleConnectivityChange(NetworkConnectivity.OFFLINE)
                coordinator.handleConnectivityChange(NetworkConnectivity.ONLINE)

                val allRecords = vault.fetchRecordings()
                assertEquals(20, expectedCancelledDiscarded)
                assertEquals(expectedSurvivingRecords, allRecords.size)
                assertEquals(0, allRecords.count { it.status == RecordingStatus.RETRYING_SCHEDULED })

                // Every surviving record MUST have an existing non-empty audio file on disk
                allRecords.forEach { record ->
                    val path = record.audioRelativePath
                    assertNotNull(path, "Record ${record.id} missing audioRelativePath")
                    val file = vault.audioFile(path ?: "")
                    assertTrue(file.exists() && file.length() > 0, "Audio file missing/empty for ${record.id}")
                }

                // Exact disk file count matches surviving records, and ZERO .tmp. leftovers!
                val diskFiles = recordingsDir.listFiles()?.toList().orEmpty()
                assertEquals(0, diskFiles.count { it.name.contains(".tmp.") || it.name.endsWith(".tmp") })
                assertEquals(expectedSurvivingRecords, diskFiles.size)
            }
        }
}
