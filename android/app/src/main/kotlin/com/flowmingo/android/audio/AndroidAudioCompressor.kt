package com.flowmingo.android.audio

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaMuxer
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.AudioCompressor
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import java.io.FileInputStream
import java.io.IOException

/**
 * Compresses 16-bit PCM WAV files into lightweight 16kHz Mono 48kbps AAC-LC (.m4a)
 * using Android hardware/software [MediaCodec] + [MediaMuxer].
 */
public class AndroidAudioCompressor(
    private val targetBitRateBps: Int = DEFAULT_BITRATE_BPS,
) : AudioCompressor {
    override suspend fun compressToM4a(
        sourceFile: File,
        destinationFile: File,
    ) {
        withContext(Dispatchers.IO) {
            val wavInfo =
                WavFileHelper.readWavInfo(sourceFile)
                    ?: throw IOException("Source file is not a valid PCM WAV: ${sourceFile.name}")
            if (wavInfo.dataSizeBytes <= 0L) {
                throw IOException("Source WAV contains no PCM payload: ${sourceFile.name}")
            }

            val bytesPerFrame = wavInfo.channels * (wavInfo.bitsPerSample / 8)
            if (bytesPerFrame <= 0) {
                throw IOException(
                    "Invalid WAV frame size: channels=${wavInfo.channels}, bits=${wavInfo.bitsPerSample}",
                )
            }

            destinationFile.parentFile?.mkdirs()
            runCatching { destinationFile.delete() }

            var codec: MediaCodec? = null
            var muxer: MediaMuxer? = null
            var muxerStarted = false
            var codecStarted = false
            var trackIndex = -1

            try {
                val format =
                    MediaFormat
                        .createAudioFormat(
                            MediaFormat.MIMETYPE_AUDIO_AAC,
                            wavInfo.sampleRate,
                            wavInfo.channels,
                        ).apply {
                            setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
                            setInteger(MediaFormat.KEY_BIT_RATE, targetBitRateBps)
                            setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, INPUT_BUFFER_BYTES)
                        }

                val encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC)
                codec = encoder
                encoder.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                encoder.start()
                codecStarted = true

                val mp4Muxer = MediaMuxer(destinationFile.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
                muxer = mp4Muxer

                val bufferInfo = MediaCodec.BufferInfo()
                val readChunk = ByteArray(INPUT_BUFFER_BYTES)
                var totalFramesFed = 0L
                var inputEosReached = false
                var outputEosReached = false
                var emptyDrainIterations = 0

                FileInputStream(sourceFile).use { input ->
                    skipExactBytes(input, WavFileHelper.HEADER_SIZE_BYTES.toLong())

                    while (!outputEosReached) {
                        var madeProgress = false

                        if (!inputEosReached) {
                            val inputIndex = encoder.dequeueInputBuffer(CODEC_TIMEOUT_US)
                            if (inputIndex >= 0) {
                                val inputBuffer = encoder.getInputBuffer(inputIndex)
                                if (inputBuffer != null) {
                                    inputBuffer.clear()
                                    val rawMaxRead = minOf(readChunk.size, inputBuffer.remaining())
                                    val maxRead = (rawMaxRead / bytesPerFrame) * bytesPerFrame
                                    val bytesRead = if (maxRead > 0) input.read(readChunk, 0, maxRead) else -1
                                    val ptsUs = (totalFramesFed * 1_000_000L) / wavInfo.sampleRate.toLong()
                                    if (bytesRead <= 0) {
                                        encoder.queueInputBuffer(
                                            inputIndex,
                                            0,
                                            0,
                                            ptsUs,
                                            MediaCodec.BUFFER_FLAG_END_OF_STREAM,
                                        )
                                        inputEosReached = true
                                    } else {
                                        val alignedBytes = (bytesRead / bytesPerFrame) * bytesPerFrame
                                        if (alignedBytes > 0) {
                                            inputBuffer.put(readChunk, 0, alignedBytes)
                                            encoder.queueInputBuffer(inputIndex, 0, alignedBytes, ptsUs, 0)
                                            totalFramesFed += (alignedBytes / bytesPerFrame).toLong()
                                        } else {
                                            encoder.queueInputBuffer(
                                                inputIndex,
                                                0,
                                                0,
                                                ptsUs,
                                                MediaCodec.BUFFER_FLAG_END_OF_STREAM,
                                            )
                                            inputEosReached = true
                                        }
                                    }
                                    madeProgress = true
                                }
                            }
                        }

                        var draining = true
                        while (draining) {
                            val outputIndex = encoder.dequeueOutputBuffer(bufferInfo, CODEC_TIMEOUT_US)
                            when {
                                outputIndex == MediaCodec.INFO_TRY_AGAIN_LATER -> {
                                    draining = false
                                }

                                outputIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                                    madeProgress = true
                                    if (!muxerStarted) {
                                        trackIndex = mp4Muxer.addTrack(encoder.outputFormat)
                                        mp4Muxer.start()
                                        muxerStarted = true
                                    }
                                }

                                outputIndex >= 0 -> {
                                    madeProgress = true
                                    val encodedData = encoder.getOutputBuffer(outputIndex)
                                    val isConfig = (bufferInfo.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                                    if (!isConfig && encodedData != null && bufferInfo.size > 0 && muxerStarted) {
                                        encodedData.position(bufferInfo.offset)
                                        encodedData.limit(bufferInfo.offset + bufferInfo.size)
                                        mp4Muxer.writeSampleData(trackIndex, encodedData, bufferInfo)
                                    }
                                    val isEos = (bufferInfo.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0
                                    encoder.releaseOutputBuffer(outputIndex, false)
                                    if (isEos) {
                                        outputEosReached = true
                                        draining = false
                                    }
                                }

                                else -> {
                                    draining = false
                                }
                            }
                        }

                        if (madeProgress) {
                            emptyDrainIterations = 0
                        } else {
                            emptyDrainIterations++
                            if (emptyDrainIterations >= MAX_EMPTY_DRAIN_ITERATIONS) {
                                throw IOException(
                                    "MediaCodec AAC encoder stalled without producing EOS after " +
                                        "$MAX_EMPTY_DRAIN_ITERATIONS iterations",
                                )
                            }
                        }
                    }
                }

                // Propagate stop() failures (e.g., invalid MP4 moov atom finalization) so the caller
                // cleans up the partial .m4a and falls back safely to uploading the original WAV.
                if (codecStarted) {
                    codecStarted = false
                    encoder.stop()
                }
                if (muxerStarted) {
                    muxerStarted = false
                    mp4Muxer.stop()
                }
            } catch (t: Throwable) {
                runCatching { destinationFile.delete() }
                throw t
            } finally {
                if (codecStarted) {
                    runCatching { codec?.stop() }
                }
                runCatching { codec?.release() }
                if (muxerStarted) {
                    runCatching { muxer?.stop() }
                }
                runCatching { muxer?.release() }
            }

            if (!destinationFile.exists() || destinationFile.length() <= 0L) {
                runCatching { destinationFile.delete() }
                throw IOException("AAC compression produced empty output file: ${destinationFile.name}")
            }
        }
    }

    private fun skipExactBytes(
        input: FileInputStream,
        bytesToSkip: Long,
    ) {
        var remaining = bytesToSkip
        while (remaining > 0L) {
            val skipped = input.skip(remaining)
            if (skipped <= 0L) {
                if (input.read() < 0) {
                    throw IOException("Unexpected EOF while skipping WAV header")
                }
                remaining -= 1L
            } else {
                remaining -= skipped
            }
        }
    }

    public companion object {
        public const val DEFAULT_BITRATE_BPS: Int = 48_000
        private const val INPUT_BUFFER_BYTES: Int = 16_384
        private const val CODEC_TIMEOUT_US: Long = 10_000L
        private const val MAX_EMPTY_DRAIN_ITERATIONS: Int = 500
    }
}
