package com.flowmingo.android.ime

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View

/**
 * Lightweight 24-bar animated audio waveform view designed for [FlowmingoInputMethodService].
 */
public class WaveformView
    @JvmOverloads
    constructor(
        context: Context,
        attrs: AttributeSet? = null,
        defStyleAttr: Int = 0,
    ) : View(context, attrs, defStyleAttr) {
        private val barPaint: Paint =
            Paint(Paint.ANTI_ALIAS_FLAG).apply {
                style = Paint.Style.FILL
                color = COLOR_IDLE
            }
        private val barRect: RectF = RectF()
        private var bars: FloatArray = FloatArray(BAR_COUNT) { 0.08f }
        private var isRecording: Boolean = false
        private var isSilentWarning: Boolean = false

        public fun updateMode(
            recording: Boolean,
            silentWarning: Boolean,
        ) {
            if (isRecording == recording && isSilentWarning == silentWarning) {
                return
            }
            isRecording = recording
            isSilentWarning = silentWarning
            barPaint.color =
                when {
                    silentWarning -> COLOR_WARNING
                    recording -> COLOR_RECORDING
                    else -> COLOR_IDLE
                }
            invalidate()
        }

        public fun updateLevels(levels: List<Float>) {
            val count = minOf(BAR_COUNT, levels.size)
            val offset = BAR_COUNT - count
            for (i in 0 until offset) {
                bars[i] = 0.08f
            }
            for (i in 0 until count) {
                bars[offset + i] = levels[levels.size - count + i].coerceIn(0.06f, 1.0f)
            }
            invalidate()
        }

        public fun updateState(
            levels: List<Float>,
            recording: Boolean,
            silentWarning: Boolean,
        ) {
            updateMode(recording = recording, silentWarning = silentWarning)
            updateLevels(levels)
        }

        override fun onDraw(canvas: Canvas) {
            super.onDraw(canvas)
            val availableWidth = (width - paddingLeft - paddingRight).toFloat()
            val availableHeight = (height - paddingTop - paddingBottom).toFloat()
            if (availableWidth <= 0f || availableHeight <= 0f) {
                return
            }

            val totalSlots = bars.size
            val slotWidth = availableWidth / totalSlots.toFloat()
            val barWidth = (slotWidth * 0.56f).coerceAtLeast(3f)
            val cornerRadius = barWidth / 2f
            val centerY = paddingTop + availableHeight / 2f

            for (i in bars.indices) {
                val fraction = if (isRecording) bars[i].coerceIn(0.10f, 1.0f) else 0.12f
                val barHeight = (availableHeight * fraction).coerceAtLeast(barWidth)
                val left = paddingLeft + i * slotWidth + (slotWidth - barWidth) / 2f
                val top = centerY - barHeight / 2f
                barRect.set(left, top, left + barWidth, top + barHeight)
                canvas.drawRoundRect(barRect, cornerRadius, cornerRadius, barPaint)
            }
        }

        public companion object {
            public const val BAR_COUNT: Int = 24
            private const val COLOR_RECORDING: Int = 0xFFE94E6B.toInt()
            private const val COLOR_WARNING: Int = 0xFFF59E0B.toInt()
            private const val COLOR_IDLE: Int = 0xFF64748B.toInt()
        }
    }
