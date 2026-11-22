package com.flowmingo.core.storage

import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import kotlinx.coroutines.test.runTest
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.io.File
import java.io.FileOutputStream
import java.nio.file.Path
import java.time.Instant
import java.util.UUID

class SQLiteRecordingVaultTest {
    @TempDir
    lateinit var tempDir: Path

    private fun openVault(): JdbcSQLiteRecordingVault =
        JdbcSQLiteRecordingVault(
            databaseFile = tempDir.resolve("flowmingo.sqlite").toFile(),
            recordingsDirectory = tempDir.resolve("recordings").toFile(),
        )

    @Test
    fun `enforces WAL journal mode and synchronous FULL PRAGMA`() =
        runTest {
            openVault().use { vault ->
                val pragma = vault.fetchPragmaInfo()
                assertEquals("wal", pragma.journalMode.lowercase())
                assertEquals(2, pragma.synchronous) // SQLite FULL = 2
            }
        }

    @Test
    fun `supports full CRUD, status filtering, and search across polished and raw transcript`() =
        runTest {
            openVault().use { vault ->
                val t1 = Instant.parse("2026-11-21T10:00:00Z")
                val t2 = Instant.parse("2026-11-21T10:01:00Z")
                val r1 =
                    RecordingRecord(
                        createdAt = t1,
                        updatedAt = t1,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "r1.m4a",
                        audioFormat = AudioFormat.M4A,
                        audioSizeBytes = 1024,
                        durationSeconds = 3.2,
                        rawTranscript = "呃 我們用 Kotlin 寫 Android",
                        polishedText = "我們用 Kotlin 開發 Android App。",
                        detectedLanguages = listOf("zh-TW", "en"),
                        micDeviceName = "Pixel Built-in Mic",
                        targetAppBundleId = "com.slack.android",
                        providerId = "gemini-flash",
                        latencyMs = 420,
                    )
                val r2 =
                    RecordingRecord(
                        createdAt = t2,
                        updatedAt = t2,
                        status = RecordingStatus.RETRYING_SCHEDULED,
                        audioRelativePath = "r2.wav",
                        audioFormat = AudioFormat.WAV,
                        audioSizeBytes = 48_044,
                        durationSeconds = 1.5,
                        errorKind = TranscriptionErrorKind.NETWORK_OFFLINE,
                        errorMessage = "offline",
                        retryCount = 1,
                        nextRetryAt = t2.plusSeconds(5),
                    )

                vault.insertRecording(r1)
                vault.insertRecording(r2)

                val fetched = vault.fetchRecording(r1.id)
                assertEquals(r1, fetched)

                val all = vault.fetchRecordings()
                assertEquals(listOf(r2.id, r1.id), all.map { it.id })

                val onlyCompleted = vault.fetchRecordings(status = RecordingStatus.COMPLETED)
                assertEquals(listOf(r1.id), onlyCompleted.map { it.id })

                val searchPolished = vault.fetchRecordings(searchQuery = "kotlin")
                assertEquals(listOf(r1.id), searchPolished.map { it.id })

                val searchRaw = vault.fetchRecordings(searchQuery = "寫 Android")
                assertEquals(listOf(r1.id), searchRaw.map { it.id })

                val retryable = vault.fetchRetryableRecordings()
                assertEquals(listOf(r2.id), retryable.map { it.id })

                // Personal dictionary CRUD
                val dict1 = DictionaryEntry(term = "Flowmingo", hints = listOf("佛羅明哥"), note = "App", enabled = true)
                val dict2 = DictionaryEntry(term = "Disabled", enabled = false)
                vault.upsertDictionaryEntry(dict1)
                vault.upsertDictionaryEntry(dict2)

                assertEquals(2, vault.fetchDictionaryEntries(enabledOnly = false).size)
                assertEquals(listOf("Flowmingo"), vault.fetchDictionaryEntries(enabledOnly = true).map { it.term })

                vault.upsertDictionaryEntry(dict1.copy(note = "Updated"))
                assertEquals("Updated", vault.fetchDictionaryEntry(dict1.id)?.note)

                vault.deleteDictionaryEntry(dict2.id)
                assertNull(vault.fetchDictionaryEntry(dict2.id))
            }
        }

    @Test
    fun `explicit delete modes support deleting audio only while preserving text and full deletion`() =
        runTest {
            openVault().use { vault ->
                val audioOnlyId = UUID.randomUUID().toString()
                val audioOnlyFile = vault.audioFile("$audioOnlyId.m4a")
                audioOnlyFile.writeBytes(byteArrayOf(1, 2, 3, 4))
                vault.insertRecording(
                    RecordingRecord(
                        id = audioOnlyId,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "$audioOnlyId.m4a",
                        audioFormat = AudioFormat.M4A,
                        audioSizeBytes = 4,
                        polishedText = "保留文字紀錄。",
                    ),
                )

                vault.deleteRecording(audioOnlyId, AudioDeletionMode.AUDIO_ONLY)
                assertFalse(audioOnlyFile.exists())
                val preserved = vault.fetchRecording(audioOnlyId)
                assertNotNull(preserved)
                assertNull(preserved?.audioRelativePath)
                assertNull(preserved?.audioFormat)
                assertEquals(0L, preserved?.audioSizeBytes)
                assertEquals("保留文字紀錄。", preserved?.polishedText)

                val fullDeleteId = UUID.randomUUID().toString()
                val fullDeleteFile = vault.audioFile("$fullDeleteId.wav")
                fullDeleteFile.writeBytes(byteArrayOf(9, 8, 7))
                vault.insertRecording(
                    RecordingRecord(
                        id = fullDeleteId,
                        status = RecordingStatus.CANCELLED_SAVED,
                        audioRelativePath = "$fullDeleteId.wav",
                        audioFormat = AudioFormat.WAV,
                        audioSizeBytes = 3,
                    ),
                )

                vault.deleteRecording(fullDeleteId, AudioDeletionMode.RECORD_AND_AUDIO)
                assertFalse(fullDeleteFile.exists())
                assertNull(vault.fetchRecording(fullDeleteId))
            }
        }

    @Test
    fun `deleteRecording mutates DB first so DB failure never leaves orphaned row pointing to deleted audio`() =
        runTest {
            openVault().use { vault ->
                val fullId = UUID.randomUUID().toString()
                val fullFile = vault.audioFile("$fullId.wav")
                fullFile.writeBytes(byteArrayOf(1, 2, 3, 4))
                vault.insertRecording(
                    RecordingRecord(
                        id = fullId,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "$fullId.wav",
                        audioFormat = AudioFormat.WAV,
                        audioSizeBytes = 4L,
                        polishedText = "DB-first delete test",
                    ),
                )

                val audioOnlyId = UUID.randomUUID().toString()
                val audioOnlyFile = vault.audioFile("$audioOnlyId.m4a")
                audioOnlyFile.writeBytes(byteArrayOf(5, 6, 7, 8))
                vault.insertRecording(
                    RecordingRecord(
                        id = audioOnlyId,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "$audioOnlyId.m4a",
                        audioFormat = AudioFormat.M4A,
                        audioSizeBytes = 4L,
                        polishedText = "DB-first audio-only test",
                    ),
                )

                java.sql.DriverManager.getConnection("jdbc:sqlite:${vault.databaseFile.absolutePath}").use { conn ->
                    conn.createStatement().use { stmt ->
                        stmt.execute(
                            "CREATE TRIGGER block_delete BEFORE DELETE ON recordings " +
                                "BEGIN SELECT RAISE(ABORT, 'simulated DB delete failure'); END;",
                        )
                        stmt.execute(
                            "CREATE TRIGGER block_update BEFORE UPDATE ON recordings " +
                                "BEGIN SELECT RAISE(ABORT, 'simulated DB update failure'); END;",
                        )
                    }
                }

                assertThrows(VaultException.StatementFailed::class.java) {
                    kotlinx.coroutines.runBlocking {
                        vault.deleteRecording(fullId, AudioDeletionMode.RECORD_AND_AUDIO)
                    }
                }
                assertTrue(fullFile.exists(), "Audio file must still exist when DB DELETE fails")

                assertThrows(VaultException.StatementFailed::class.java) {
                    kotlinx.coroutines.runBlocking {
                        vault.deleteRecording(audioOnlyId, AudioDeletionMode.AUDIO_ONLY)
                    }
                }
                assertTrue(audioOnlyFile.exists(), "Audio file must still exist when DB UPDATE fails")
            }
        }

    @Test
    fun `swapAudioFile verifies new file is non-empty, updates DB first, then removes old wav`() =
        runTest {
            openVault().use { vault ->
                val id = UUID.randomUUID().toString()
                val oldWav = vault.audioFile("$id.wav")
                WavFileHelper.synthesizeSineWaveWav(oldWav, durationSeconds = 1.0)

                vault.insertRecording(
                    RecordingRecord(
                        id = id,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "$id.wav",
                        audioFormat = AudioFormat.WAV,
                        audioSizeBytes = oldWav.length(),
                        polishedText = "已完成。",
                    ),
                )

                // Missing replacement must throw and preserve original wav
                assertThrows(VaultException.InvalidAudioReplacement::class.java) {
                    kotlinx.coroutines.runBlocking {
                        vault.swapAudioFile(id, "$id.m4a", AudioFormat.M4A)
                    }
                }
                assertTrue(oldWav.exists())

                // 0-byte replacement must throw and preserve original wav
                val emptyM4a = vault.audioFile("$id.m4a")
                emptyM4a.writeBytes(ByteArray(0))
                assertThrows(VaultException.InvalidAudioReplacement::class.java) {
                    kotlinx.coroutines.runBlocking {
                        vault.swapAudioFile(id, "$id.m4a", AudioFormat.M4A)
                    }
                }
                assertTrue(oldWav.exists())

                // Valid replacement swaps DB path and deletes old wav
                emptyM4a.writeBytes(byteArrayOf(0, 0, 0, 24, 102, 116, 121, 112))
                val swapped = vault.swapAudioFile(id, "$id.m4a", AudioFormat.M4A)
                assertEquals("$id.m4a", swapped.audioRelativePath)
                assertEquals(AudioFormat.M4A, swapped.audioFormat)
                assertEquals(8L, swapped.audioSizeBytes)
                assertFalse(oldWav.exists())
                assertTrue(emptyM4a.exists())
            }
        }

    @Test
    fun `performCrashRecovery rescues stuck rows, repairs wavs, flags header-only, and scans orphans`() =
        runTest {
            openVault().use { vault ->
                val now = Instant.parse("2026-11-21T15:00:00Z")

                // 1. Stuck RECORDING with unfinalized WAV (kill -9 mid-recording)
                val stuckRecordingId = UUID.randomUUID().toString()
                val stuckWav = vault.audioFile("$stuckRecordingId.wav")
                FileOutputStream(stuckWav).use { out ->
                    WavFileHelper.writePlaceholderHeader(out)
                    out.write(ByteArray(32_000) { 12 }) // 1.0s of 16kHz 16-bit mono PCM
                }
                vault.insertRecording(
                    RecordingRecord(
                        id = stuckRecordingId,
                        status = RecordingStatus.RECORDING,
                        audioRelativePath = "$stuckRecordingId.wav",
                        audioFormat = AudioFormat.WAV,
                    ),
                )

                // 2. Stuck RECORDED_PENDING with valid WAV
                val stuckPendingId = UUID.randomUUID().toString()
                val pendingWav = vault.audioFile("$stuckPendingId.wav")
                WavFileHelper.synthesizeSineWaveWav(pendingWav, durationSeconds = 0.5)
                vault.insertRecording(
                    RecordingRecord(
                        id = stuckPendingId,
                        status = RecordingStatus.RECORDED_PENDING,
                        audioRelativePath = "$stuckPendingId.wav",
                        audioFormat = AudioFormat.WAV,
                        audioSizeBytes = pendingWav.length(),
                    ),
                )

                // 3. Stuck TRANSCRIBING with valid M4A
                val stuckTranscribingId = UUID.randomUUID().toString()
                val transcribingM4a = vault.audioFile("$stuckTranscribingId.m4a")
                transcribingM4a.writeBytes(byteArrayOf(1, 2, 3, 4, 5, 6))
                vault.insertRecording(
                    RecordingRecord(
                        id = stuckTranscribingId,
                        status = RecordingStatus.TRANSCRIBING,
                        audioRelativePath = "$stuckTranscribingId.m4a",
                        audioFormat = AudioFormat.M4A,
                        audioSizeBytes = 6,
                    ),
                )

                // 4. Stuck RECORDING with header-only 44-byte WAV (0 PCM payload -> corrupted)
                val headerOnlyId = UUID.randomUUID().toString()
                val headerOnlyWav = vault.audioFile("$headerOnlyId.wav")
                FileOutputStream(headerOnlyWav).use { WavFileHelper.writePlaceholderHeader(it) }
                vault.insertRecording(
                    RecordingRecord(
                        id = headerOnlyId,
                        status = RecordingStatus.RECORDING,
                        audioRelativePath = "$headerOnlyId.wav",
                        audioFormat = AudioFormat.WAV,
                    ),
                )

                // 5. Completed record whose UUID also has an old leftover wav file (must NOT duplicate as orphan!)
                val completedId = UUID.randomUUID().toString()
                vault.audioFile("$completedId.m4a").writeBytes(byteArrayOf(7, 7, 7))
                WavFileHelper.synthesizeSineWaveWav(vault.audioFile("$completedId.wav"), durationSeconds = 0.5)
                vault.insertRecording(
                    RecordingRecord(
                        id = completedId,
                        status = RecordingStatus.COMPLETED,
                        audioRelativePath = "$completedId.m4a",
                        audioFormat = AudioFormat.M4A,
                        audioSizeBytes = 3,
                        polishedText = "已完成。",
                    ),
                )

                // 6. Temporary .tmp.m4a file (must be ignored by orphan scanner!)
                vault.audioFile("${UUID.randomUUID()}.tmp.m4a").writeBytes(byteArrayOf(5, 5, 5))

                // 7. True orphan unfinalized WAV on disk (must be repaired & inserted as RETRYING_SCHEDULED!)
                val orphanFile = File(vault.recordingsDirectory, "${UUID.randomUUID()}.wav")
                FileOutputStream(orphanFile).use { out ->
                    WavFileHelper.writePlaceholderHeader(out)
                    out.write(ByteArray(16_000) { 20 }) // 0.5s PCM
                }

                val report = vault.performCrashRecovery(now)

                assertEquals(
                    setOf(stuckRecordingId, stuckPendingId, stuckTranscribingId),
                    report.rescuedRecordingIds.toSet(),
                )
                assertEquals(listOf(headerOnlyId), report.corruptedRecordingIds)
                assertEquals(1, report.orphanRecordingIds.size)

                // Verify stuck WAV was actually repaired on disk
                val repairedInfo = WavFileHelper.readWavInfo(stuckWav)
                assertNotNull(repairedInfo)
                assertEquals(32_000L, repairedInfo?.dataSizeBytes)
                assertEquals(1.0, repairedInfo?.durationSeconds ?: 0.0, 0.001)

                val rescuedRecord = vault.fetchRecording(stuckRecordingId)
                assertEquals(RecordingStatus.RETRYING_SCHEDULED, rescuedRecord?.status)
                assertEquals(now, rescuedRecord?.nextRetryAt)
                assertEquals(1.0, rescuedRecord?.durationSeconds ?: 0.0, 0.001)

                val corruptedRecord = vault.fetchRecording(headerOnlyId)
                assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, corruptedRecord?.status)
                assertEquals(TranscriptionErrorKind.AUDIO_CORRUPTED, corruptedRecord?.errorKind)

                val orphanRecord = vault.fetchRecording(report.orphanRecordingIds.first())
                assertEquals(RecordingStatus.RETRYING_SCHEDULED, orphanRecord?.status)
                assertEquals(orphanFile.name, orphanRecord?.audioRelativePath)
                assertEquals(AudioFormat.WAV, orphanRecord?.audioFormat)
                assertEquals(16_000L, WavFileHelper.readWavInfo(orphanFile)?.dataSizeBytes)
            }
        }
}
