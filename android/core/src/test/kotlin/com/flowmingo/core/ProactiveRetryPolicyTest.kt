package com.flowmingo.core.retry

import com.flowmingo.core.model.RecordingStatus
import com.flowmingo.core.model.TranscriptionErrorKind
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.time.Instant

class ProactiveRetryPolicyTest {
    private val policy = ProactiveRetryPolicy()

    @Test
    fun `backoff schedule follows 2 5 15 30 60 and caps at 60 seconds`() {
        assertEquals(2.0, policy.delaySeconds(-1))
        assertEquals(2.0, policy.delaySeconds(0))
        assertEquals(5.0, policy.delaySeconds(1))
        assertEquals(15.0, policy.delaySeconds(2))
        assertEquals(30.0, policy.delaySeconds(3))
        assertEquals(60.0, policy.delaySeconds(4))
        assertEquals(60.0, policy.delaySeconds(5))
        assertEquals(60.0, policy.delaySeconds(100))
    }

    @Test
    fun `classifies retryable vs action required errors accurately`() {
        val retryable =
            listOf(
                TranscriptionErrorKind.NETWORK_OFFLINE,
                TranscriptionErrorKind.TIMEOUT,
                TranscriptionErrorKind.RATE_LIMITED,
                TranscriptionErrorKind.SERVER_ERROR,
                TranscriptionErrorKind.INVALID_RESPONSE,
                TranscriptionErrorKind.UNKNOWN,
            )
        val nonRetryable =
            listOf(
                TranscriptionErrorKind.AUTH_INVALID,
                TranscriptionErrorKind.QUOTA_EXCEEDED,
                TranscriptionErrorKind.AUDIO_CORRUPTED,
            )

        retryable.forEach { kind ->
            assertTrue(policy.isRetryable(kind), "$kind should be retryable")
            assertTrue(kind.userFacingSummary.isNotBlank())
        }
        nonRetryable.forEach { kind ->
            assertFalse(policy.isRetryable(kind), "$kind should require action")
            assertTrue(kind.userFacingSummary.isNotBlank())
        }
    }

    @Test
    fun `decide computes nextRetryAt for retryable errors and fails action required for permanent errors`() {
        val base = Instant.parse("2026-11-21T12:00:00Z")

        val retryDecision = policy.decide(TranscriptionErrorKind.NETWORK_OFFLINE, currentRetryCount = 2, now = base)
        assertEquals(RecordingStatus.RETRYING_SCHEDULED, retryDecision.nextStatus)
        assertEquals(15.0, retryDecision.delaySeconds)
        assertEquals(base.plusSeconds(15), retryDecision.nextRetryAt)
        assertEquals(
            base.plusSeconds(15),
            policy.nextRetryTimestamp(TranscriptionErrorKind.NETWORK_OFFLINE, currentRetryCount = 2, now = base),
        )

        val authDecision = policy.decide(TranscriptionErrorKind.AUTH_INVALID, currentRetryCount = 0, now = base)
        assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, authDecision.nextStatus)
        assertNull(authDecision.delaySeconds)
        assertNull(authDecision.nextRetryAt)
        assertNull(policy.nextRetryTimestamp(TranscriptionErrorKind.AUTH_INVALID, currentRetryCount = 0, now = base))

        val cappedDecision = policy.decide(TranscriptionErrorKind.SERVER_ERROR, currentRetryCount = 3, now = base)
        assertEquals(RecordingStatus.FAILED_ACTION_REQUIRED, cappedDecision.nextStatus)
        assertNull(cappedDecision.delaySeconds)
        assertNull(cappedDecision.nextRetryAt)
    }
}
