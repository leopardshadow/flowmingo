package com.flowmingo.core.retry

import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import java.time.Instant

public enum class NetworkConnectivity {
    ONLINE,
    OFFLINE,
}

public data class RetryDecision(
    val nextStatus: RecordingStatus,
    val delaySeconds: Double?,
    val nextRetryAt: Instant?,
)

/**
 * Exponential backoff policy ([2, 5, 15, 30, 60] seconds), auto-retry cap, and error retry classification.
 */
public class ProactiveRetryPolicy(
    backoffScheduleSeconds: List<Double> = DEFAULT_BACKOFF_SCHEDULE,
    public val maxAutoRetries: Int? = DEFAULT_MAX_AUTO_RETRIES,
) {
    public val backoffScheduleSeconds: List<Double> =
        backoffScheduleSeconds.ifEmpty { DEFAULT_BACKOFF_SCHEDULE }

    public fun delaySeconds(retryCount: Int): Double {
        val clampedIndex = retryCount.coerceIn(0, backoffScheduleSeconds.lastIndex)
        return backoffScheduleSeconds[clampedIndex]
    }

    public fun isRetryable(kind: TranscriptionErrorKind): Boolean = kind.isRetryable

    public fun decide(
        errorKind: TranscriptionErrorKind,
        currentRetryCount: Int,
        now: Instant,
    ): RetryDecision {
        if (!isRetryable(errorKind)) {
            return RetryDecision(
                nextStatus = RecordingStatus.FAILED_ACTION_REQUIRED,
                delaySeconds = null,
                nextRetryAt = null,
            )
        }

        if (maxAutoRetries != null && currentRetryCount >= maxAutoRetries) {
            return RetryDecision(
                nextStatus = RecordingStatus.FAILED_ACTION_REQUIRED,
                delaySeconds = null,
                nextRetryAt = null,
            )
        }

        val delay = delaySeconds(currentRetryCount)
        val delayMillis = (delay * 1000.0).toLong()
        return RetryDecision(
            nextStatus = RecordingStatus.RETRYING_SCHEDULED,
            delaySeconds = delay,
            nextRetryAt = now.plusMillis(delayMillis),
        )
    }

    public fun nextRetryTimestamp(
        errorKind: TranscriptionErrorKind,
        currentRetryCount: Int,
        now: Instant,
    ): Instant? = decide(errorKind = errorKind, currentRetryCount = currentRetryCount, now = now).nextRetryAt

    public companion object {
        public val DEFAULT_BACKOFF_SCHEDULE: List<Double> = listOf(2.0, 5.0, 15.0, 30.0, 60.0)
        public const val DEFAULT_MAX_AUTO_RETRIES: Int = 3
    }
}
