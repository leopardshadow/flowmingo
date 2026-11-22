package com.flowmingo.core.audio

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class SilentMicWatchdogTest {
    @Test
    fun `computeRmsDbfs handles silence and full-scale signals for float and pcm16`() {
        assertEquals(SilentMicWatchdog.FLOOR_DBFS, SilentMicWatchdog.computeRmsDbfs(FloatArray(0)))
        assertEquals(SilentMicWatchdog.FLOOR_DBFS, SilentMicWatchdog.computeRmsDbfs(FloatArray(256) { 0.0f }))
        assertEquals(SilentMicWatchdog.FLOOR_DBFS, SilentMicWatchdog.computeRmsDbfs(ShortArray(256) { 0 }))

        val fullScaleFloat = SilentMicWatchdog.computeRmsDbfs(FloatArray(256) { 1.0f })
        assertEquals(0.0f, fullScaleFloat, 0.01f)

        val halfScaleFloat = SilentMicWatchdog.computeRmsDbfs(FloatArray(256) { 0.5f })
        assertEquals(-6.02f, halfScaleFloat, 0.05f)

        val loudPcm = SilentMicWatchdog.computeRmsDbfs(ShortArray(256) { 16384 })
        assertEquals(-6.02f, loudPcm, 0.05f)
    }

    @Test
    fun `normalizeLevel clamps cleanly between 0 and 1`() {
        assertEquals(0.0f, SilentMicWatchdog.normalizeLevel(-160.0f), 0.001f)
        assertEquals(0.0f, SilentMicWatchdog.normalizeLevel(-60.0f), 0.001f)
        assertEquals(0.5f, SilentMicWatchdog.normalizeLevel(-30.0f), 0.001f)
        assertEquals(1.0f, SilentMicWatchdog.normalizeLevel(0.0f), 0.001f)
        assertEquals(1.0f, SilentMicWatchdog.normalizeLevel(5.0f), 0.001f)
    }

    @Test
    fun `triggers silent warning at 3 seconds continuous silence and clears on speech`() {
        val watchdog = SilentMicWatchdog(silenceThresholdDBFS = -55.0f, warningDurationSeconds = 3.0)
        val silentSamples = FloatArray(160) { 0.0f }
        val speechSamples = FloatArray(160) { 0.25f }

        val s0 = watchdog.ingest(silentSamples, timestampSeconds = 10.0)
        assertFalse(s0.isSilentWarningActive)
        assertEquals(0.0, s0.continuousSilenceDurationSeconds, 0.001)

        val s2 = watchdog.ingest(silentSamples, timestampSeconds = 12.9)
        assertFalse(s2.isSilentWarningActive)
        assertEquals(2.9, s2.continuousSilenceDurationSeconds, 0.001)

        val s3 = watchdog.ingest(silentSamples, timestampSeconds = 13.0)
        assertTrue(s3.isSilentWarningActive)
        assertTrue(watchdog.isWarningActive)
        assertEquals(3.0, s3.continuousSilenceDurationSeconds, 0.001)

        val sSpeech = watchdog.ingest(speechSamples, timestampSeconds = 13.2)
        assertFalse(sSpeech.isSilentWarningActive)
        assertFalse(watchdog.isWarningActive)
        assertEquals(0.0, sSpeech.continuousSilenceDurationSeconds, 0.001)
        assertTrue(sSpeech.normalizedLevel > 0.5f)
    }

    @Test
    fun `reset clears warning state and starts fresh silence window`() {
        val watchdog = SilentMicWatchdog()
        watchdog.ingest(rmsDbfs = -80.0f, timestampSeconds = 1.0)
        val triggered = watchdog.ingest(rmsDbfs = -80.0f, timestampSeconds = 4.5)
        assertTrue(triggered.isSilentWarningActive)

        watchdog.reset()
        assertFalse(watchdog.isWarningActive)
        assertEquals(0.0, watchdog.continuousSilenceDurationSeconds, 0.001)

        val fresh = watchdog.ingest(rmsDbfs = -80.0f, timestampSeconds = 5.0)
        assertFalse(fresh.isSilentWarningActive)
        assertEquals(0.0, fresh.continuousSilenceDurationSeconds, 0.001)
    }
}
