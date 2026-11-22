package com.flowmingo.core.audio

import java.io.File
import java.io.FileOutputStream
import java.io.OutputStream
import java.io.RandomAccessFile
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.PI
import kotlin.math.roundToInt
import kotlin.math.sin

public data class WavFileInfo(
    val sampleRate: Int,
    val channels: Int,
    val bitsPerSample: Int,
    val dataSizeBytes: Long,
    val durationSeconds: Double,
)

/**
 * Crash-safe 16kHz Mono 16-bit PCM WAV header writer, reader, and crash-recovery repair utility.
 */
public object WavFileHelper {
    public const val HEADER_SIZE_BYTES: Int = 44
    public const val DEFAULT_SAMPLE_RATE: Int = 16_000
    public const val DEFAULT_CHANNELS: Int = 1
    public const val DEFAULT_BITS_PER_SAMPLE: Int = 16

    private const val PCM_AUDIO_FORMAT: Short = 1
    private const val FMT_CHUNK_SIZE: Int = 16
    private const val RIFF_HEADER_OVERHEAD: Long = 36L

    public fun writePlaceholderHeader(
        outputStream: OutputStream,
        sampleRate: Int = DEFAULT_SAMPLE_RATE,
        channels: Int = DEFAULT_CHANNELS,
        bitsPerSample: Int = DEFAULT_BITS_PER_SAMPLE,
    ) {
        val header = buildHeaderBytes(sampleRate, channels, bitsPerSample, dataSizeBytes = 0L)
        outputStream.write(header)
        outputStream.flush()
    }

    /**
     * Patches the RIFF chunk size and data chunk size directly from the actual file length on disk,
     * aligning down to whole sample frames if a mid-write crash left a trailing partial sample.
     *
     * Returns `null` if the file does not exist, lacks a valid RIFF/WAVE PCM header, or contains
     * 0 bytes of PCM audio payload (e.g., 0-byte or header-only 44-byte file).
     */
    public fun finalizeOrRepairHeader(
        file: File,
        defaultSampleRate: Int = DEFAULT_SAMPLE_RATE,
        defaultChannels: Int = DEFAULT_CHANNELS,
        defaultBitsPerSample: Int = DEFAULT_BITS_PER_SAMPLE,
    ): WavFileInfo? {
        if (!file.exists() || !file.isFile) {
            return null
        }
        val fileLength = file.length()
        if (fileLength <= HEADER_SIZE_BYTES) {
            return null
        }

        RandomAccessFile(file, "rw").use { raf ->
            val headerBytes = ByteArray(HEADER_SIZE_BYTES)
            val bytesRead = raf.read(headerBytes)
            if (bytesRead < HEADER_SIZE_BYTES) {
                return null
            }

            if (!isRiffWaveHeader(headerBytes)) {
                return null
            }

            val fmtChunkId = String(headerBytes, 12, 4, Charsets.US_ASCII)
            val dataChunkId = String(headerBytes, 36, 4, Charsets.US_ASCII)
            if (fmtChunkId != "fmt " || dataChunkId != "data") {
                return null
            }

            val parsed = ByteBuffer.wrap(headerBytes).order(ByteOrder.LITTLE_ENDIAN)
            if (parsed.getInt(16) != FMT_CHUNK_SIZE) {
                return null
            }
            val audioFormat = parsed.getShort(20)
            if (audioFormat != PCM_AUDIO_FORMAT) {
                return null
            }

            val channels = parsed.getShort(22).toInt().takeIf { it > 0 } ?: defaultChannels
            val sampleRate = parsed.getInt(24).takeIf { it > 0 } ?: defaultSampleRate
            val bitsPerSample = parsed.getShort(34).toInt().takeIf { it > 0 && it % 8 == 0 } ?: defaultBitsPerSample
            val blockAlign = channels * (bitsPerSample / 8)
            val byteRate = sampleRate * blockAlign
            if (blockAlign <= 0 || byteRate <= 0) {
                return null
            }

            val rawPayloadBytes = fileLength - HEADER_SIZE_BYTES
            val alignedDataBytes = (rawPayloadBytes / blockAlign) * blockAlign
            if (alignedDataBytes <= 0L) {
                return null
            }

            val clampedDataBytes = alignedDataBytes.coerceAtMost(Int.MAX_VALUE.toLong() - RIFF_HEADER_OVERHEAD)
            val repairedHeader = buildHeaderBytes(sampleRate, channels, bitsPerSample, clampedDataBytes)

            raf.seek(0L)
            raf.write(repairedHeader)
            if (HEADER_SIZE_BYTES + clampedDataBytes != fileLength) {
                raf.setLength(HEADER_SIZE_BYTES + clampedDataBytes)
            }
            raf.fd.sync()

            val durationSeconds = clampedDataBytes.toDouble() / byteRate.toDouble()
            return WavFileInfo(
                sampleRate = sampleRate,
                channels = channels,
                bitsPerSample = bitsPerSample,
                dataSizeBytes = clampedDataBytes,
                durationSeconds = durationSeconds,
            )
        }
    }

    public fun readWavInfo(file: File): WavFileInfo? {
        if (!file.exists() || !file.isFile || file.length() < HEADER_SIZE_BYTES) {
            return null
        }

        val headerBytes = ByteArray(HEADER_SIZE_BYTES)
        RandomAccessFile(file, "r").use { raf ->
            if (raf.read(headerBytes) < HEADER_SIZE_BYTES) {
                return null
            }
        }
        if (!isRiffWaveHeader(headerBytes)) {
            return null
        }

        val fmtChunkId = String(headerBytes, 12, 4, Charsets.US_ASCII)
        val dataChunkId = String(headerBytes, 36, 4, Charsets.US_ASCII)
        if (fmtChunkId != "fmt " || dataChunkId != "data") {
            return null
        }

        val buffer = ByteBuffer.wrap(headerBytes).order(ByteOrder.LITTLE_ENDIAN)
        val audioFormat = buffer.getShort(20)
        if (audioFormat != PCM_AUDIO_FORMAT) {
            return null
        }

        val channels = buffer.getShort(22).toInt()
        val sampleRate = buffer.getInt(24)
        val bitsPerSample = buffer.getShort(34).toInt()
        val dataSizeBytes = buffer.getInt(40).toLong() and 0xFFFF_FFFFL

        if (channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0 || bitsPerSample % 8 != 0) {
            return null
        }
        val byteRate = sampleRate.toLong() * channels.toLong() * (bitsPerSample / 8).toLong()
        if (byteRate <= 0L) {
            return null
        }

        return WavFileInfo(
            sampleRate = sampleRate,
            channels = channels,
            bitsPerSample = bitsPerSample,
            dataSizeBytes = dataSizeBytes,
            durationSeconds = dataSizeBytes.toDouble() / byteRate.toDouble(),
        )
    }

    public fun hasRiffWaveHeader(file: File): Boolean {
        if (!file.exists() || !file.isFile || file.length() < 12L) {
            return false
        }
        val prefix = ByteArray(12)
        RandomAccessFile(file, "r").use { raf ->
            if (raf.read(prefix) < 12) {
                return false
            }
        }
        return isRiffWaveHeader(prefix)
    }

    public fun synthesizeSineWaveWav(
        file: File,
        durationSeconds: Double,
        frequencyHz: Double = 440.0,
        sampleRate: Int = DEFAULT_SAMPLE_RATE,
        channels: Int = DEFAULT_CHANNELS,
        amplitude: Double = 0.5,
    ): WavFileInfo {
        require(durationSeconds > 0.0) { "durationSeconds must be positive" }
        require(sampleRate > 0) { "sampleRate must be positive" }
        require(channels > 0) { "channels must be positive" }

        file.parentFile?.mkdirs()
        val totalFrames = (durationSeconds * sampleRate).roundToInt().coerceAtLeast(1)
        val pcmBytes = ByteArray(totalFrames * channels * 2)
        val buffer = ByteBuffer.wrap(pcmBytes).order(ByteOrder.LITTLE_ENDIAN)
        val clampedAmp = amplitude.coerceIn(0.0, 1.0)

        for (frame in 0 until totalFrames) {
            val angle = 2.0 * PI * frequencyHz * frame.toDouble() / sampleRate.toDouble()
            val sample =
                (sin(angle) * clampedAmp * Short.MAX_VALUE)
                    .roundToInt()
                    .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                    .toShort()
            repeat(channels) {
                buffer.putShort(sample)
            }
        }

        FileOutputStream(file).use { out ->
            writePlaceholderHeader(out, sampleRate = sampleRate, channels = channels, bitsPerSample = 16)
            out.write(pcmBytes)
            out.flush()
        }

        return finalizeOrRepairHeader(
            file = file,
            defaultSampleRate = sampleRate,
            defaultChannels = channels,
            defaultBitsPerSample = 16,
        ) ?: error("Failed to finalize synthesized WAV file: ${file.absolutePath}")
    }

    private fun isRiffWaveHeader(bytes: ByteArray): Boolean {
        if (bytes.size < 12) {
            return false
        }
        val riff = String(bytes, 0, 4, Charsets.US_ASCII)
        val wave = String(bytes, 8, 4, Charsets.US_ASCII)
        return riff == "RIFF" && wave == "WAVE"
    }

    private fun buildHeaderBytes(
        sampleRate: Int,
        channels: Int,
        bitsPerSample: Int,
        dataSizeBytes: Long,
    ): ByteArray {
        val blockAlign = (channels * (bitsPerSample / 8)).toShort()
        val byteRate = sampleRate * blockAlign.toInt()
        val riffChunkSize = (RIFF_HEADER_OVERHEAD + dataSizeBytes).toInt()
        val dataChunkSize = dataSizeBytes.toInt()

        val buffer = ByteBuffer.allocate(HEADER_SIZE_BYTES).order(ByteOrder.LITTLE_ENDIAN)
        buffer.put("RIFF".toByteArray(Charsets.US_ASCII))
        buffer.putInt(riffChunkSize)
        buffer.put("WAVE".toByteArray(Charsets.US_ASCII))
        buffer.put("fmt ".toByteArray(Charsets.US_ASCII))
        buffer.putInt(FMT_CHUNK_SIZE)
        buffer.putShort(PCM_AUDIO_FORMAT)
        buffer.putShort(channels.toShort())
        buffer.putInt(sampleRate)
        buffer.putInt(byteRate)
        buffer.putShort(blockAlign)
        buffer.putShort(bitsPerSample.toShort())
        buffer.put("data".toByteArray(Charsets.US_ASCII))
        buffer.putInt(dataChunkSize)
        return buffer.array()
    }
}
