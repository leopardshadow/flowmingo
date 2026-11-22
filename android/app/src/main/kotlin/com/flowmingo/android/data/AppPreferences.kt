package com.flowmingo.android.data

import android.content.Context
import android.content.SharedPreferences
import com.flowmingo.core.provider.GeminiAudioProvider

/**
 * Persists user-configurable Gemini model and preferred audio input device settings.
 */
public class AppPreferences(
    context: Context,
) {
    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    public var selectedModel: String
        get() =
            prefs.getString(KEY_SELECTED_MODEL, GeminiAudioProvider.DEFAULT_MODEL)
                ?: GeminiAudioProvider.DEFAULT_MODEL
        set(value) {
            val cleaned = value.trim().ifEmpty { GeminiAudioProvider.DEFAULT_MODEL }
            prefs.edit().putString(KEY_SELECTED_MODEL, cleaned).apply()
        }

    public var selectedAudioInputDeviceId: Int?
        get() =
            if (prefs.contains(KEY_AUDIO_INPUT_DEVICE_ID)) {
                prefs.getInt(KEY_AUDIO_INPUT_DEVICE_ID, NO_DEVICE_ID).takeIf { it != NO_DEVICE_ID }
            } else {
                null
            }
        set(value) {
            val editor = prefs.edit()
            if (value == null) {
                editor.remove(KEY_AUDIO_INPUT_DEVICE_ID)
            } else {
                editor.putInt(KEY_AUDIO_INPUT_DEVICE_ID, value)
            }
            editor.apply()
        }

    public companion object {
        private const val PREFS_NAME: String = "flowmingo_preferences"
        private const val KEY_SELECTED_MODEL: String = "selected_model"
        private const val KEY_AUDIO_INPUT_DEVICE_ID: String = "selected_audio_input_device_id"
        private const val NO_DEVICE_ID: Int = Int.MIN_VALUE

        public val PRESET_MODELS: List<String> =
            listOf(
                "gemini-3.5-flash-lite",
                "gemini-3.6-flash",
                "gemini-3.8-flash",
                "gemini-4-hydrogen",
                "gemini-2.5-flash-lite",
            )
    }
}
