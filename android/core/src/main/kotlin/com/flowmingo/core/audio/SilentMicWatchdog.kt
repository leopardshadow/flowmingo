package com.flowmingo.core.audio

import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sqrt

public data class AudioMeterSnapshot(
    val rmsDBFS: Float,
    val normalizedLevel: Float,
    val isSilentWarningActive: Boolean,
    val continuousSilenceDurationSeconds: Double,
)

/**
 * Monitors real-time microphone RMS levels and raises a warning after continuous silence.
 */
public class SilentMicWatchdog(
    public val silenceThresholdDBFS: Float = DEFAULT_SILENCE_THRESHOLD_DBFS,
    public val warningDurationSeconds: Double = DEFAULT_WARNING_DURATION_SECONDS,
) {
    public var isWarningActive: Boolean = false
        private set

    public var continuousSilenceDurationSeconds: Double = 0.0
        private set

    private var silenceStartTimestampSeconds: Double? = null

    public fun reset() {
        isWarningActive = false
        continuousSilenceDurationSeconds = 0.0
        silenceStartTimestampSeconds = null
    }

    public fun ingest(
        samples: FloatArray,
        timestampSeconds: Double,
    ): AudioMeterSnapshot {
        val rmsDbfs = computeRmsDbfs(samples)
        return ingest(rmsDbfs = rmsDbfs, timestampSeconds = timestampSeconds)
    }

    public fun ingest(
        pcm16Samples: ShortArray,
        timestampSeconds: Double,
    ): AudioMeterSnapshot {
        val rmsDbfs = computeRmsDbfs(pcm16Samples)
        return ingest(rmsDbfs = rmsDbfs, timestampSeconds = timestampSeconds)
    }

    public fun ingest(
        rmsDbfs: Float,
        timestampSeconds: Double,
    ): AudioMeterSnapshot {
        if (rmsDbfs < silenceThresholdDBFS) {
            val start = silenceStartTimestampSeconds
            if (start != null) {
                continuousSilenceDurationSeconds = max(0.0, timestampSeconds - start)
            } else {
                silenceStartTimestampSeconds = timestampSeconds
                continuousSilenceDurationSeconds = 0.0
            }
            if (continuousSilenceDurationSeconds >= warningDurationSeconds) {
                isWarningActive = true
            }
        } else {
            silenceStartTimestampSeconds = null
            continuousSilenceDurationSeconds = 0.0
            isWarningActive = false
        }

        return AudioMeterSnapshot(
            rmsDBFS = rmsDbfs,
            normalizedLevel = normalizeLevel(rmsDbfs),
            isSilentWarningActive = isWarningActive,
            continuousSilenceDurationSeconds = continuousSilenceDurationSeconds,
        )
    }

    public companion object {
        public const val FLOOR_DBFS: Float = -160.0f
        public const val DEFAULT_SILENCE_THRESHOLD_DBFS: Float = -55.0f
        public const val DEFAULT_WARNING_DURATION_SECONDS: Double = 3.0

        public fun computeRmsDbfs(samples: FloatArray): Float {
            if (samples.isEmpty()) {
                return FLOOR_DBFS
            }
            var sumOfSquares = 0.0
            for (sample in samples) {
                val value = sample.toDouble()
                sumOfSquares += value * value
            }
            val rms = sqrt(sumOfSquares / samples.size.toDouble())
            if (rms <= 1e-8) {
                return FLOOR_DBFS
            }
            val dbfs = (20.0 * log10(rms)).toFloat()
            return min(0.0f, max(FLOOR_DBFS, dbfs))
        }

        public fun computeRmsDbfs(pcm16Samples: ShortArray): Float {
            if (pcm16Samples.isEmpty()) {
                return FLOOR_DBFS
            }
            var sumOfSquares = 0.0
            for (sample in pcm16Samples) {
                val normalized = sample.toDouble() / 32768.0
                sumOfSquares += normalized * normalized
            }
            val rms = sqrt(sumOfSquares / pcm16Samples.size.toDouble())
            if (rms <= 1e-8) {
                return FLOOR_DBFS
            }
            val dbfs = (20.0 * log10(rms)).toFloat()
            return min(0.0f, max(FLOOR_DBFS, dbfs))
        }

        public fun normalizeLevel(
            dbfs: Float,
            minDbfs: Float = -60.0f,
            maxDbfs: Float = 0.0f,
        ): Float {
            if (maxDbfs <= minDbfs) {
                return 0.0f
            }
            val ratio = (dbfs - minDbfs) / (maxDbfs - minDbfs)
            return min(1.0f, max(0.0f, ratio))
        }
    }
}
