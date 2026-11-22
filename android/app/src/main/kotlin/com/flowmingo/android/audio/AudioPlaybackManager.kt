package com.flowmingo.android.audio

import android.media.AudioAttributes
import android.media.MediaPlayer
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.File

/**
 * Simple inline audio player for replaying saved recordings inside HistoryScreen.
 */
public class AudioPlaybackManager {
    private val lock = Any()
    private var mediaPlayer: MediaPlayer? = null

    private val mutablePlayingRecordId: MutableStateFlow<String?> = MutableStateFlow(null)
    public val playingRecordId: StateFlow<String?> = mutablePlayingRecordId.asStateFlow()

    public fun togglePlayback(
        recordId: String,
        audioFile: File,
    ): Boolean {
        synchronized(lock) {
            if (mutablePlayingRecordId.value == recordId) {
                stopLocked()
                return false
            }
            stopLocked()
            if (!audioFile.exists() || !audioFile.isFile || audioFile.length() <= 0L) {
                return false
            }

            val player = MediaPlayer()
            return try {
                player.setAudioAttributes(
                    AudioAttributes
                        .Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
                        .build(),
                )
                player.setDataSource(audioFile.absolutePath)
                player.setOnCompletionListener {
                    stop()
                }
                player.setOnErrorListener { _, _, _ ->
                    stop()
                    true
                }
                player.prepare()
                player.start()
                mediaPlayer = player
                mutablePlayingRecordId.value = recordId
                true
            } catch (_: Throwable) {
                runCatching { player.release() }
                mutablePlayingRecordId.value = null
                false
            }
        }
    }

    public fun stop() {
        synchronized(lock) {
            stopLocked()
        }
    }

    private fun stopLocked() {
        val current = mediaPlayer
        mediaPlayer = null
        mutablePlayingRecordId.value = null
        if (current != null) {
            runCatching {
                if (current.isPlaying) {
                    current.stop()
                }
            }
            runCatching { current.release() }
        }
    }
}
