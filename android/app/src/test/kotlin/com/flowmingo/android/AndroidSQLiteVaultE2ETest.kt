package com.flowmingo.android

import android.app.Application
import androidx.test.core.app.ApplicationProvider
import com.flowmingo.android.data.AndroidSQLiteRecordingVault
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.model.AudioDeletionMode
import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.RecordingRecord
import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.storage.VaultException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File
import java.io.FileOutputStream
import java.nio.file.Files
import java.time.Instant

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = Application::class)
public class AndroidSQLiteVaultE2ETest {
    private lateinit var tempDir: File
    private lateinit var dbFile: File
    private lateinit var recordingsDir: File
    private lateinit var vault: AndroidSQLiteRecordingVault

    @Before
    public fun setUp() {
        val context = ApplicationProvider.getApplicationContext<Application>()
        tempDir = Files.createTempDirectory("flowmingo-android-vault-e2e-").toFile()
        dbFile = File(tempDir, "vault/flowmingo.sqlite")
        recordingsDir = File(tempDir, "recordings")
        vault =
            AndroidSQLiteRecordingVault(
                context = context,
                databaseFile = dbFile,
                recordingsDirectory = recordingsDir,
                ioDispatcher = Dispatchers.Unconfined,
            )
    }

    @After
    public fun tearDown() {
        vault.close()
        tempDir.deleteRecursively()
    }

    @Test
    public fun walAndFullSynchronousAreEnabled() =
        runBlocking {
            val pragma = vault.fetchPragmaInfo()
            assertEquals("wal", pragma.journalMode.lowercase())
            assertEquals(2, pragma.synchronous)
        }

    @Test
    public fun crudSearchAndStatusFilteringWork() =
        runBlocking {
            val baseTime = Instant.parse("2026-11-22T01:00:00Z")
            val r1 =
                RecordingRecord(
                    id = "rec-completed-1",
                    createdAt = baseTime,
                    updatedAt = baseTime,
                    status = RecordingStatus.COMPLETED,
                    audioRelativePath = "rec-completed-1.m4a",
                    audioFormat = AudioFormat.M4A,
                    audioSizeBytes = 2048L,
                    durationSeconds = 4.2,
                    rawTranscript = "呃 使用 Kotlin 寫 Android App",
                    polishedText = "使用 Kotlin 開發 Android App。",
                    detectedLanguages = listOf("zh-TW", "en"),
                    micDeviceName = "內建麥克風",
                    providerId = "gemini-flash",
                    latencyMs = 420,
                )
            val r2 =
                RecordingRecord(
                    id = "rec-retry-2",
                    createdAt = baseTime.plusSeconds(10),
                    updatedAt = baseTime.plusSeconds(10),
                    status = RecordingStatus.RETRYING_SCHEDULED,
                    audioRelativePath = "rec-retry-2.wav",
                    audioFormat = AudioFormat.WAV,
                    audioSizeBytes = 32044L,
                    durationSeconds = 1.0,
                    errorKind = TranscriptionErrorKind.NETWORK_OFFLINE,
                    errorMessage = "Offline",
                    retryCount = 1,
                    nextRetryAt = baseTime.plusSeconds(15),
                )

            vault.insertRecording(r1)
            vault.insertRecording(r2)

            val fetched = vault.fetchRecording(r1.id)
            assertNotNull(fetched)
            assertEquals(r1.polishedText, fetched?.polishedText)
            assertEquals(listOf("zh-TW", "en"), fetched?.detectedLanguages)

            val all = vault.fetchRecordings()
            assertEquals(listOf(r2.id, r1.id), all.map { it.id })

            val bySearch = vault.fetchRecordings(searchQuery = "kotlin")
            assertEquals(listOf(r1.id), bySearch.map { it.id })

            val retryable = vault.fetchRetryableRecordings()
            assertEquals(listOf(r2.id), retryable.map { it.id })
        }

    @Test
    public fun explicitDeletionModesPreserveOrRemoveDataCorrectly() =
        runBlocking {
            val audioOnlyFile = vault.audioFile("rec-audio-only.m4a").apply { writeBytes(ByteArray(256) { 1 }) }
            val deleteAllFile = vault.audioFile("rec-delete-all.m4a").apply { writeBytes(ByteArray(256) { 2 }) }

            val recAudioOnly =
                RecordingRecord(
                    id = "rec-audio-only",
                    status = RecordingStatus.COMPLETED,
                    audioRelativePath = audioOnlyFile.name,
                    audioFormat = AudioFormat.M4A,
                    audioSizeBytes = audioOnlyFile.length(),
                    polishedText = "保留這段文字。",
                )
            val recDeleteAll =
                RecordingRecord(
                    id = "rec-delete-all",
                    status = RecordingStatus.COMPLETED,
                    audioRelativePath = deleteAllFile.name,
                    audioFormat = AudioFormat.M4A,
                    audioSizeBytes = deleteAllFile.length(),
                    polishedText = "整筆刪除。",
                )

            vault.insertRecording(recAudioOnly)
            vault.insertRecording(recDeleteAll)

            vault.deleteRecording(recAudioOnly.id, AudioDeletionMode.AUDIO_ONLY)
            assertFalse(audioOnlyFile.exists())
            val remaining = vault.fetchRecording(recAudioOnly.id)
            assertNotNull(remaining)
            assertNull(remaining?.audioRelativePath)
            assertNull(remaining?.audioFormat)
            assertEquals(0L, remaining?.audioSizeBytes)
            assertEquals("保留這段文字。", remaining?.polishedText)

            vault.deleteRecording(recDeleteAll.id, AudioDeletionMode.RECORD_AND_AUDIO)
            assertFalse(deleteAllFile.exists())
            assertNull(vault.fetchRecording(recDeleteAll.id))
        }

    @Test
    public fun safeAudioSwapValidatesReplacementBeforeDeletingOldFile() =
        runBlocking {
            val oldWav = vault.audioFile("swap-1.wav")
            WavFileHelper.synthesizeSineWaveWav(oldWav, durationSeconds = 0.5)

            val record =
                RecordingRecord(
                    id = "swap-1",
                    status = RecordingStatus.COMPLETED,
                    audioRelativePath = oldWav.name,
                    audioFormat = AudioFormat.WAV,
                    audioSizeBytes = oldWav.length(),
                )
            vault.insertRecording(record)

            // Reject missing/empty replacement without touching old WAV.
            val emptyM4a = vault.audioFile("swap-1.empty.m4a").apply { writeBytes(ByteArray(0)) }
            val rejected =
                runCatching {
                    vault.swapAudioFile(record.id, emptyM4a.name, AudioFormat.M4A)
                }.exceptionOrNull()
            assertTrue(rejected is VaultException.InvalidAudioReplacement)
            assertTrue(oldWav.exists())

            // Valid replacement updates DB first, then removes old WAV.
            val validM4a = vault.audioFile("swap-1.m4a").apply { writeBytes(ByteArray(512) { 7 }) }
            val swapped = vault.swapAudioFile(record.id, validM4a.name, AudioFormat.M4A)
            assertEquals("swap-1.m4a", swapped.audioRelativePath)
            assertEquals(AudioFormat.M4A, swapped.audioFormat)
            assertEquals(512L, swapped.audioSizeBytes)
            assertFalse(oldWav.exists())
            assertTrue(validM4a.exists())
        }

    @Test
    public fun crashRecoveryRescuesStuckRecordsRepairsWavAndDiscoversOrphans() =
        runBlocking {
            val now = Instant.parse("2026-11-22T02:00:00Z")

            // 1. Stuck RECORDING with unpatched placeholder WAV header (simulating kill -9 mid-recording)
            val crashedWav = vault.audioFile("stuck-recording.wav")
            FileOutputStream(crashedWav).use { out ->
                WavFileHelper.writePlaceholderHeader(out)
                out.write(ByteArray(16_000) { 0x1A }) // 0.5s of 16kHz mono PCM16
            }
            vault.insertRecording(
                RecordingRecord(
                    id = "stuck-recording",
                    status = RecordingStatus.RECORDING,
                    audioRelativePath = crashedWav.name,
                    audioFormat = AudioFormat.WAV,
                ),
            )

            // 2. Stuck RECORDED_PENDING & TRANSCRIBING with valid audio
            val pendingWav = vault.audioFile("stuck-pending.wav")
            WavFileHelper.synthesizeSineWaveWav(pendingWav, durationSeconds = 0.25)
            vault.insertRecording(
                RecordingRecord(
                    id = "stuck-pending",
                    status = RecordingStatus.RECORDED_PENDING,
                    audioRelativePath = pendingWav.name,
                    audioFormat = AudioFormat.WAV,
                    audioSizeBytes = pendingWav.length(),
                ),
            )

            val transcribingM4a = vault.audioFile("stuck-transcribing.m4a").apply { writeBytes(ByteArray(1024) { 3 }) }
            vault.insertRecording(
                RecordingRecord(
                    id = "stuck-transcribing",
                    status = RecordingStatus.TRANSCRIBING,
                    audioRelativePath = transcribingM4a.name,
                    audioFormat = AudioFormat.M4A,
                    audioSizeBytes = transcribingM4a.length(),
                ),
            )

            // 3. Stuck RECORDING with header-only (0 PCM payload) WAV -> corrupted
            val headerOnlyWav = vault.audioFile("stuck-corrupted.wav")
            FileOutputStream(headerOnlyWav).use { out -> WavFileHelper.writePlaceholderHeader(out) }
            vault.insertRecording(
                RecordingRecord(
                    id = "stuck-corrupted",
                    status = RecordingStatus.RECORDING,
                    audioRelativePath = headerOnlyWav.name,
                    audioFormat = AudioFormat.WAV,
                ),
            )

            // 4. Orphan WAV on disk (must be discovered & repaired)
            val orphanWav = vault.audioFile("orphan-audio-001.wav")
            FileOutputStream(orphanWav).use { out ->
                WavFileHelper.writePlaceholderHeader(out)
                out.write(ByteArray(8_000) { 0x22 })
            }

            // 5. Temp file & file matching existing UUID must be ignored
            vault.audioFile("temp-upload.tmp.m4a").writeBytes(ByteArray(512) { 9 })
            vault.audioFile("stuck-transcribing.wav").apply {
                WavFileHelper.synthesizeSineWaveWav(this, durationSeconds = 0.2)
            }

            val report = vault.performCrashRecovery(now)

            assertEquals(
                setOf("stuck-recording", "stuck-pending", "stuck-transcribing"),
                report.rescuedRecordingIds.toSet(),
            )
            assertEquals(listOf("stuck-corrupted"), report.corruptedRecordingIds)
            assertEquals(1, report.orphanRecordingIds.size)

            val repairedInfo = WavFileHelper.readWavInfo(crashedWav)
            assertNotNull(repairedInfo)
            assertEquals(16_000L, repairedInfo?.dataSizeBytes)

            val rescuedRow = vault.fetchRecording("stuck-recording")
            assertEquals(RecordingStatus.RETRYING_SCHEDULED, rescuedRow?.status)
            assertEquals(crashedWav.length(), rescuedRow?.audioSizeBytes)

            val corruptedRow = vault.fetchRecording("stuck-corrupted")
            assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, corruptedRow?.status)
            assertEquals(TranscriptionErrorKind.AUDIO_CORRUPTED, corruptedRow?.errorKind)

            val orphanRow = vault.fetchRecording(report.orphanRecordingIds.first())
            assertNotNull(orphanRow)
            assertEquals(RecordingStatus.RETRYING_SCHEDULED, orphanRow?.status)
            assertEquals("orphan-audio-001.wav", orphanRow?.audioRelativePath)
        }

    @Test
    public fun dictionaryCrudAndEnabledOnlyFilterWork() =
        runBlocking {
            val enabled = DictionaryEntry(id = "d1", term = "Flowmingo", hints = listOf("佛羅明哥"), enabled = true)
            val disabled = DictionaryEntry(id = "d2", term = "GRDB", hints = listOf("G R D B"), enabled = false)
            vault.upsertDictionaryEntry(enabled)
            vault.upsertDictionaryEntry(disabled)

            assertEquals(2, vault.fetchDictionaryEntries(enabledOnly = false).size)
            assertEquals(listOf("Flowmingo"), vault.fetchDictionaryEntries(enabledOnly = true).map { it.term })

            vault.deleteDictionaryEntry("d1")
            assertNull(vault.fetchDictionaryEntry("d1"))
        }
}
