package com.flowmingo.android.ime

import android.animation.ObjectAnimator
import android.animation.ValueAnimator
import android.content.Context
import android.content.Intent
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.inputmethodservice.InputMethodService
import android.os.Build
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import com.flowmingo.android.FlowmingoAppContainer
import com.flowmingo.android.FlowmingoApplication
import com.flowmingo.android.ui.MainActivity
import com.flowmingo.core.model.HUDState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import java.util.Locale

/**
 * Native Android Voice Keyboard IME allowing one-tap dictation directly into any Android text field.
 * Built with lightweight native Android Views to guarantee rock-solid IME window lifecycle stability.
 */
public class FlowmingoInputMethodService : InputMethodService() {
    private val serviceScope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    private var hudObserveJob: Job? = null
    private var waveformObserveJob: Job? = null
    private var dotPulseAnimator: ObjectAnimator? = null

    private var connectionHandle: ImeConnectionHandle? = null
    private var statusDotView: View? = null
    private var statusTitleText: TextView? = null
    private var micNameText: TextView? = null
    private var timerText: TextView? = null
    private var silentBannerLayout: LinearLayout? = null
    private var retryBannerLayout: LinearLayout? = null
    private var retryBannerText: TextView? = null
    private var retryActionButton: Button? = null
    private var waveformView: WaveformView? = null
    private var micButton: Button? = null
    private var cancelButton: Button? = null

    private var activeActionRecordId: String? = null
    private var actionRequiresSettings: Boolean = false

    private val appContainer: FlowmingoAppContainer?
        get() = FlowmingoApplication.containerOrNull(this)

    override fun onCreateInputView(): View {
        stopDotPulseAnimation()
        val root = buildKeyboardView()
        observeAppState()
        return root
    }

    override fun onStartInputView(
        info: EditorInfo?,
        restarting: Boolean,
    ) {
        super.onStartInputView(info, restarting)
        attachCurrentConnection(info)
    }

    override fun onFinishInputView(finishingInput: Boolean) {
        detachCurrentConnection()
        super.onFinishInputView(finishingInput)
    }

    override fun onDestroy() {
        stopDotPulseAnimation()
        hudObserveJob?.cancel()
        waveformObserveJob?.cancel()
        detachCurrentConnection()
        serviceScope.cancel()
        super.onDestroy()
    }

    private fun attachCurrentConnection(info: EditorInfo?) {
        val handle =
            object : ImeConnectionHandle {
                override val targetPackageName: String? = info?.packageName

                override fun isConnected(): Boolean = currentInputConnection != null

                override fun commitText(text: String): Boolean {
                    val ic = currentInputConnection ?: return false
                    return ic.commitText(text, 1)
                }
            }
        connectionHandle = handle
        appContainer?.imeBridge?.attach(handle)
    }

    private fun detachCurrentConnection() {
        val current = connectionHandle
        connectionHandle = null
        appContainer?.imeBridge?.detach(current)
    }

    private fun observeAppState() {
        hudObserveJob?.cancel()
        waveformObserveJob?.cancel()
        val container = appContainer ?: return

        hudObserveJob =
            serviceScope.launch {
                combine(
                    container.hudState,
                    container.elapsedRecordingSeconds,
                    container.activeMicName,
                ) { hud, elapsed, micName ->
                    ImeHudSnapshot(hud = hud, elapsedSeconds = elapsed, micName = micName)
                }.collect { snapshot ->
                    renderHudSnapshot(snapshot)
                }
            }

        // Collect 30Hz waveform levels independently to avoid mutating buttons/drawables 30 times/second.
        waveformObserveJob =
            serviceScope.launch {
                container.waveformBars.collect { bars ->
                    waveformView?.updateLevels(bars)
                }
            }
    }

    private fun renderHudSnapshot(snapshot: ImeHudSnapshot) {
        val hud = snapshot.hud
        val isRecording = hud is HUDState.Recording
        val isSilentWarning = (hud as? HUDState.Recording)?.silentWarning == true

        waveformView?.updateMode(
            recording = isRecording,
            silentWarning = isSilentWarning,
        )

        micNameText?.text = "麥克風：${snapshot.micName}"
        timerText?.text =
            if (isRecording) {
                formatDuration(snapshot.elapsedSeconds)
            } else {
                "00:00"
            }

        silentBannerLayout?.visibility = if (isSilentWarning) View.VISIBLE else View.GONE
        cancelButton?.isEnabled = isRecording
        cancelButton?.alpha = if (isRecording) 1.0f else 0.45f

        if (isRecording) {
            startDotPulseAnimation()
        } else {
            stopDotPulseAnimation()
        }

        when (hud) {
            HUDState.Idle -> {
                setDotColor(COLOR_DOT_IDLE)
                statusTitleText?.text = "點擊麥克風開始語音輸入"
                updateMicButton(isRecording = false, enabled = true, label = "開始錄音")
                retryBannerLayout?.visibility = View.GONE
            }

            is HUDState.Recording -> {
                setDotColor(if (hud.silentWarning) COLOR_AMBER else COLOR_RED_RECORDING)
                statusTitleText?.text = if (hud.silentWarning) "偵測不到聲音" else "錄音中（再按一次結束）"
                updateMicButton(isRecording = true, enabled = true, label = "結束錄音")
                retryBannerLayout?.visibility = View.GONE
            }

            is HUDState.Transcribing -> {
                setDotColor(COLOR_BLUE)
                statusTitleText?.text = "AI 轉錄與潤飾中..."
                updateMicButton(isRecording = false, enabled = false, label = "處理中...")
                retryBannerLayout?.visibility = View.GONE
            }

            is HUDState.Retrying -> {
                setDotColor(COLOR_AMBER)
                statusTitleText?.text = "已保留音檔，等待重試"
                updateMicButton(isRecording = false, enabled = true, label = "開始錄音")
                activeActionRecordId = hud.recordId
                actionRequiresSettings = false
                retryBannerText?.text = hud.errorKind.userFacingSummary
                retryActionButton?.text = "立即重試"
                retryBannerLayout?.visibility = View.VISIBLE
            }

            is HUDState.ActionRequired -> {
                setDotColor(COLOR_CORAL)
                statusTitleText?.text = "需要檢視設定"
                updateMicButton(isRecording = false, enabled = true, label = "開始錄音")
                activeActionRecordId = hud.recordId
                actionRequiresSettings = true
                retryBannerText?.text = hud.errorKind.userFacingSummary
                retryActionButton?.text = "開啟設定"
                retryBannerLayout?.visibility = View.VISIBLE
            }

            is HUDState.Completed -> {
                setDotColor(COLOR_GREEN)
                statusTitleText?.text = "完成！點擊麥克風繼續輸入"
                updateMicButton(isRecording = false, enabled = true, label = "開始錄音")
                retryBannerLayout?.visibility = View.GONE
            }
        }
    }

    private fun startDotPulseAnimation() {
        val dot = statusDotView ?: return
        val existing = dotPulseAnimator
        if (existing != null && existing.isRunning) {
            return
        }
        dotPulseAnimator =
            ObjectAnimator.ofFloat(dot, View.ALPHA, 1.0f, 0.25f).apply {
                duration = 600L
                repeatMode = ValueAnimator.REVERSE
                repeatCount = ValueAnimator.INFINITE
                start()
            }
    }

    private fun stopDotPulseAnimation() {
        dotPulseAnimator?.cancel()
        dotPulseAnimator = null
        statusDotView?.alpha = 1.0f
    }

    private fun buildKeyboardView(): View {
        val root =
            LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setBackgroundColor(COLOR_BG_DARK)
                setPadding(dp(14), dp(12), dp(14), dp(14))
            }

        val headerRow =
            LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
            }

        val dot =
            View(this).apply {
                layoutParams = LinearLayout.LayoutParams(dp(10), dp(10)).apply { marginEnd = dp(8) }
                background =
                    GradientDrawable().apply {
                        shape = GradientDrawable.OVAL
                        setColor(COLOR_DOT_IDLE)
                    }
            }
        statusDotView = dot

        val title =
            TextView(this).apply {
                text = "點擊麥克風開始語音輸入"
                setTextColor(COLOR_TEXT_PRIMARY)
                textSize = 14f
                setTypeface(typeface, Typeface.BOLD)
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
        statusTitleText = title

        val timer =
            TextView(this).apply {
                text = "00:00"
                setTextColor(COLOR_TEXT_SECONDARY)
                textSize = 13f
                typeface = Typeface.MONOSPACE
            }
        timerText = timer

        headerRow.addView(dot)
        headerRow.addView(title)
        headerRow.addView(timer)
        root.addView(headerRow)

        val micSubtitle =
            TextView(this).apply {
                text = "麥克風：系統預設麥克風"
                setTextColor(COLOR_TEXT_SECONDARY)
                textSize = 12f
                setPadding(0, dp(4), 0, dp(8))
            }
        micNameText = micSubtitle
        root.addView(micSubtitle)

        val silentBanner =
            LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                visibility = View.GONE
                background = roundedRect(COLOR_AMBER_BG, dp(10))
                setPadding(dp(10), dp(8), dp(10), dp(8))
                layoutParams =
                    LinearLayout
                        .LayoutParams(
                            LinearLayout.LayoutParams.MATCH_PARENT,
                            LinearLayout.LayoutParams.WRAP_CONTENT,
                        ).apply { bottomMargin = dp(8) }
            }
        val silentLabel =
            TextView(this).apply {
                text = "連續 3 秒無聲音，請確認麥克風或切換輸入源"
                setTextColor(COLOR_AMBER_TEXT)
                textSize = 12f
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
        val switchMicBtn =
            createChipButton("切換輸入源", COLOR_AMBER) {
                val container = appContainer ?: return@createChipButton
                serviceScope.launch {
                    val name = container.cycleNextAudioInputDevice()
                    Toast.makeText(this@FlowmingoInputMethodService, "已切換至：$name", Toast.LENGTH_SHORT).show()
                }
            }
        silentBanner.addView(silentLabel)
        silentBanner.addView(switchMicBtn)
        silentBannerLayout = silentBanner
        root.addView(silentBanner)

        val retryBanner =
            LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                visibility = View.GONE
                background = roundedRect(COLOR_CARD_DARK, dp(10))
                setPadding(dp(10), dp(8), dp(10), dp(8))
                layoutParams =
                    LinearLayout
                        .LayoutParams(
                            LinearLayout.LayoutParams.MATCH_PARENT,
                            LinearLayout.LayoutParams.WRAP_CONTENT,
                        ).apply { bottomMargin = dp(8) }
            }
        val retryText =
            TextView(this).apply {
                setTextColor(COLOR_TEXT_PRIMARY)
                textSize = 12f
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            }
        retryBannerText = retryText
        val retryBtn =
            createChipButton("立即重試", COLOR_CORAL) {
                if (actionRequiresSettings) {
                    openMainActivity()
                } else {
                    val targetId = activeActionRecordId ?: return@createChipButton
                    serviceScope.launch { appContainer?.retryRecording(targetId) }
                }
            }
        retryActionButton = retryBtn
        retryBanner.addView(retryText)
        retryBanner.addView(retryBtn)
        retryBannerLayout = retryBanner
        root.addView(retryBanner)

        val waveform =
            WaveformView(this).apply {
                layoutParams =
                    LinearLayout
                        .LayoutParams(
                            LinearLayout.LayoutParams.MATCH_PARENT,
                            dp(54),
                        ).apply { bottomMargin = dp(12) }
                background = roundedRect(COLOR_CARD_DARK, dp(12))
                setPadding(dp(12), dp(8), dp(12), dp(8))
            }
        waveformView = waveform
        root.addView(waveform)

        val controlsRow =
            LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
            }

        val switchImeBtn =
            createActionButton("鍵盤", COLOR_BUTTON_NEUTRAL) {
                switchBackToPreviousKeyboard()
            }
        val cancelBtn =
            createActionButton("取消", COLOR_BUTTON_NEUTRAL) {
                serviceScope.launch { appContainer?.cancelRecording() }
            }.apply {
                isEnabled = false
                alpha = 0.45f
            }
        cancelButton = cancelBtn

        val mainMicBtn =
            Button(this).apply {
                text = "開始錄音"
                isAllCaps = false
                setTextColor(COLOR_WHITE)
                textSize = 15f
                setTypeface(typeface, Typeface.BOLD)
                background = roundedRect(COLOR_CORAL, dp(28))
                layoutParams =
                    LinearLayout
                        .LayoutParams(0, dp(56), 1.8f)
                        .apply {
                            marginStart = dp(6)
                            marginEnd = dp(6)
                        }
                setOnClickListener { handleMicButtonClick() }
            }
        micButton = mainMicBtn

        val backspaceBtn =
            createActionButton("⌫", COLOR_BUTTON_NEUTRAL) {
                currentInputConnection?.deleteSurroundingText(1, 0)
            }
        val enterBtn =
            createActionButton("↵", COLOR_BUTTON_NEUTRAL) {
                sendEnterAction()
            }

        controlsRow.addView(switchImeBtn)
        controlsRow.addView(cancelBtn)
        controlsRow.addView(mainMicBtn)
        controlsRow.addView(backspaceBtn)
        controlsRow.addView(enterBtn)
        root.addView(controlsRow)

        return root
    }

    private fun handleMicButtonClick() {
        val container = appContainer ?: return
        if (!container.hasRecordAudioPermission()) {
            Toast.makeText(this, "請先授予 Flowmingo 麥克風權限", Toast.LENGTH_LONG).show()
            openMainActivity()
            return
        }
        serviceScope.launch {
            container.toggleRecording()
        }
    }

    private fun switchBackToPreviousKeyboard() {
        val switched =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                switchToPreviousInputMethod()
            } else {
                false
            }
        if (!switched) {
            val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager
            imm?.showInputMethodPicker()
        }
    }

    private fun sendEnterAction() {
        val ic = currentInputConnection ?: return
        val editorInfo = currentInputEditorInfo
        val actionId =
            if (editorInfo != null) {
                editorInfo.imeOptions and EditorInfo.IME_MASK_ACTION
            } else {
                EditorInfo.IME_ACTION_NONE
            }
        if (actionId != EditorInfo.IME_ACTION_NONE && actionId != EditorInfo.IME_ACTION_UNSPECIFIED) {
            ic.performEditorAction(actionId)
        } else {
            ic.sendKeyEvent(KeyEvent(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_ENTER))
            ic.sendKeyEvent(KeyEvent(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_ENTER))
        }
    }

    private fun openMainActivity() {
        val intent =
            Intent(this, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            }
        runCatching { startActivity(intent) }
    }

    private fun updateMicButton(
        isRecording: Boolean,
        enabled: Boolean,
        label: String,
    ) {
        micButton?.apply {
            text = label
            isEnabled = enabled
            (background as? GradientDrawable)?.setColor(
                if (isRecording) COLOR_RED_RECORDING else COLOR_CORAL,
            )
            alpha = if (enabled) 1.0f else 0.6f
        }
    }

    private fun setDotColor(color: Int) {
        (statusDotView?.background as? GradientDrawable)?.setColor(color)
    }

    private fun createActionButton(
        label: String,
        bgColor: Int,
        onClick: () -> Unit,
    ): Button =
        Button(this).apply {
            text = label
            isAllCaps = false
            setTextColor(COLOR_TEXT_PRIMARY)
            textSize = 13f
            background = roundedRect(bgColor, dp(14))
            layoutParams =
                LinearLayout
                    .LayoutParams(0, dp(48), 1f)
                    .apply {
                        marginStart = dp(3)
                        marginEnd = dp(3)
                    }
            setPadding(dp(4), 0, dp(4), 0)
            setOnClickListener { onClick() }
        }

    private fun createChipButton(
        label: String,
        bgColor: Int,
        onClick: () -> Unit,
    ): Button =
        Button(this).apply {
            text = label
            isAllCaps = false
            setTextColor(COLOR_WHITE)
            textSize = 12f
            minHeight = dp(32)
            minimumHeight = dp(32)
            background = roundedRect(bgColor, dp(8))
            setPadding(dp(10), dp(4), dp(10), dp(4))
            setOnClickListener { onClick() }
        }

    private fun roundedRect(
        color: Int,
        radiusPx: Int,
    ): GradientDrawable =
        GradientDrawable().apply {
            shape = GradientDrawable.RECTANGLE
            cornerRadius = radiusPx.toFloat()
            setColor(color)
        }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun formatDuration(totalSeconds: Int): String {
        val minutes = totalSeconds / 60
        val seconds = totalSeconds % 60
        return String.format(Locale.US, "%02d:%02d", minutes, seconds)
    }

    private data class ImeHudSnapshot(
        val hud: HUDState,
        val elapsedSeconds: Int,
        val micName: String,
    )

    private companion object {
        private const val COLOR_BG_DARK: Int = 0xFF111827.toInt()
        private const val COLOR_CARD_DARK: Int = 0xFF1F2937.toInt()
        private const val COLOR_BUTTON_NEUTRAL: Int = 0xFF374151.toInt()
        private const val COLOR_CORAL: Int = 0xFFE94E6B.toInt()
        private const val COLOR_RED_RECORDING: Int = 0xFFDC2626.toInt()
        private const val COLOR_AMBER: Int = 0xFFD97706.toInt()
        private const val COLOR_AMBER_BG: Int = 0xFF451A03.toInt()
        private const val COLOR_AMBER_TEXT: Int = 0xFFFDE68A.toInt()
        private const val COLOR_BLUE: Int = 0xFF3B82F6.toInt()
        private const val COLOR_GREEN: Int = 0xFF10B981.toInt()
        private const val COLOR_DOT_IDLE: Int = 0xFF64748B.toInt()
        private const val COLOR_TEXT_PRIMARY: Int = 0xFFF9FAFB.toInt()
        private const val COLOR_TEXT_SECONDARY: Int = 0xFF9CA3AF.toInt()
        private const val COLOR_WHITE: Int = 0xFFFFFFFF.toInt()
    }
}
