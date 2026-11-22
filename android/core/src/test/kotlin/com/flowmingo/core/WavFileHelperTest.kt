package com.flowmingo.core.audio

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.io.TempDir
import java.io.FileOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.file.Path

class WavFileHelperTest {
    @TempDir
    lateinit var tempDir: Path

    @Test
    fun `writePlaceholderHeader writes valid 44-byte RIFF WAVE PCM header`() {
        val wavFile = tempDir.resolve("placeholder.wav").toFile()
        FileOutputStream(wavFile).use { out ->
            WavFileHelper.writePlaceholderHeader(out)
        }

        assertEquals(44L, wavFile.length())
        assertTrue(WavFileHelper.hasRiffWaveHeader(wavFile))

        val bytes = wavFile.readBytes()
        assertEquals("RIFF", String(bytes, 0, 4, Charsets.US_ASCII))
        assertEquals("WAVE", String(bytes, 8, 4, Charsets.US_ASCII))
        assertEquals("fmt ", String(bytes, 12, 4, Charsets.US_ASCII))
        assertEquals("data", String(bytes, 36, 4, Charsets.US_ASCII))

        val header = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(36, header.getInt(4))
        assertEquals(16, header.getInt(16))
        assertEquals(1.toShort(), header.getShort(20)) // PCM
        assertEquals(1.toShort(), header.getShort(22)) // Mono
        assertEquals(16_000, header.getInt(24)) // 16kHz
        assertEquals(32_000, header.getInt(28)) // byteRate = 16000 * 1 * 2
        assertEquals(2.toShort(), header.getShort(32)) // blockAlign
        assertEquals(16.toShort(), header.getShort(34)) // bitsPerSample
        assertEquals(0, header.getInt(40)) // placeholder data size
    }

    @Test
    fun `finalizeOrRepairHeader repairs crash-truncated unfinalized PCM wav into valid playable wav`() {
        val wavFile = tempDir.resolve("crashed.wav").toFile()
        // Simulate recording 1.5 seconds of 16kHz mono 16-bit PCM (= 48,000 bytes) plus 1 stray byte from kill -9
        val expectedPcmBytes = 16_000 * 2 * 3 / 2 // 48,000 bytes = 1.5s
        FileOutputStream(wavFile).use { out ->
            WavFileHelper.writePlaceholderHeader(out)
            out.write(ByteArray(expectedPcmBytes + 1) { (it % 127).toByte() })
        }

        // Before repair, header still says dataSize = 0
        val beforeInfo = WavFileHelper.readWavInfo(wavFile)
        assertNotNull(beforeInfo)
        assertEquals(0L, beforeInfo?.dataSizeBytes)

        // Crash recovery repairs header directly from actual file length (aligning odd byte down to 2-byte sample)
        val repaired = WavFileHelper.finalizeOrRepairHeader(wavFile)
        assertNotNull(repaired)
        assertEquals(16_000, repaired?.sampleRate)
        assertEquals(1, repaired?.channels)
        assertEquals(16, repaired?.bitsPerSample)
        assertEquals(expectedPcmBytes.toLong(), repaired?.dataSizeBytes)
        assertEquals(1.5, repaired?.durationSeconds ?: 0.0, 0.001)
        assertEquals((44 + expectedPcmBytes).toLong(), wavFile.length())

        // Subsequent readWavInfo matches repaired sizes exactly
        val afterInfo = WavFileHelper.readWavInfo(wavFile)
        assertEquals(repaired, afterInfo)

        val header = ByteBuffer.wrap(wavFile.readBytes().copyOfRange(0, 44)).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(36 + expectedPcmBytes, header.getInt(4))
        assertEquals(expectedPcmBytes, header.getInt(40))
    }

    @Test
    fun `finalizeOrRepairHeader returns null for header-only 44-byte or empty or non-wav file`() {
        val emptyFile = tempDir.resolve("empty.wav").toFile()
        emptyFile.writeBytes(ByteArray(0))
        assertNull(WavFileHelper.finalizeOrRepairHeader(emptyFile))

        val headerOnlyFile = tempDir.resolve("header_only.wav").toFile()
        FileOutputStream(headerOnlyFile).use { WavFileHelper.writePlaceholderHeader(it) }
        assertNull(WavFileHelper.finalizeOrRepairHeader(headerOnlyFile))

        val garbageFile = tempDir.resolve("garbage.wav").toFile()
        garbageFile.writeBytes("not a valid wav header at all but longer than 44 bytes of text!".toByteArray())
        assertFalse(WavFileHelper.hasRiffWaveHeader(garbageFile))
        assertNull(WavFileHelper.finalizeOrRepairHeader(garbageFile))
    }

    @Test
    fun `synthesizeSineWaveWav produces valid WAV with accurate duration and readable PCM`() {
        val wavFile = tempDir.resolve("sine.wav").toFile()
        val info = WavFileHelper.synthesizeSineWaveWav(wavFile, durationSeconds = 2.0, frequencyHz = 440.0)

        assertEquals(16_000, info.sampleRate)
        assertEquals(1, info.channels)
        assertEquals(16, info.bitsPerSample)
        assertEquals(64_000L, info.dataSizeBytes)
        assertEquals(2.0, info.durationSeconds, 0.001)
        assertEquals(64_044L, wavFile.length())
        assertEquals(info, WavFileHelper.readWavInfo(wavFile))
    }

    @Test
    fun `finalizeOrRepairHeader rejects WAV with JUNK chunk at bytes 36 to 39 without corrupting file`() {
        val junkWav = tempDir.resolve("with_junk_chunk.wav").toFile()
        val originalBytes =
            ByteBuffer
                .allocate(128)
                .order(ByteOrder.LITTLE_ENDIAN)
                .apply {
                    put("RIFF".toByteArray(Charsets.US_ASCII))
                    putInt(120)
                    put("WAVE".toByteArray(Charsets.US_ASCII))
                    put("fmt ".toByteArray(Charsets.US_ASCII))
                    putInt(16)
                    putShort(1) // PCM
                    putShort(1) // Mono
                    putInt(16_000)
                    putInt(32_000)
                    putShort(2)
                    putShort(16)
                    // Non-standard JUNK chunk at offset 36 instead of "data"
                    put("JUNK".toByteArray(Charsets.US_ASCII))
                    putInt(16)
                    put(ByteArray(16) { 0x5A })
                    put("data".toByteArray(Charsets.US_ASCII))
                    putInt(60)
                    put(ByteArray(60) { 0x11 })
                }.array()
        junkWav.writeBytes(originalBytes)

        val result = WavFileHelper.finalizeOrRepairHeader(junkWav)
        assertNull(result)
        assertTrue(originalBytes.contentEquals(junkWav.readBytes()), "Non-standard WAV must not be modified")
    }
}
