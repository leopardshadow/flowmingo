package com.flowmingo.android.audio

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.Build
import androidx.core.content.ContextCompat
import com.flowmingo.core.audio.SilentMicWatchdog
import com.flowmingo.core.audio.WavFileHelper
import com.flowmingo.core.coordinator.AudioCapturer
import com.flowmingo.core.model.AudioCaptureStartInfo
import com.flowmingo.core.model.AudioCaptureStopInfo
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.atomic.AtomicBoolean

public data class AudioInputDevice(
    val id: Int,
    val name: String,
    val typeLabel: String,
)

public data class AudioLevelPacket(
    val pcm16Samples: ShortArray,
    val timestampSeconds: Double,
    val normalizedLevel: Float,
) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is AudioLevelPacket) return false
        return pcm16Samples.contentEquals(other.pcm16Samples) &&
            timestampSeconds == other.timestampSeconds &&
            normalizedLevel == other.normalizedLevel
    }

    override fun hashCode(): Int {
        var result = pcm16Samples.contentHashCode()
        result = 31 * result + timestampSeconds.hashCode()
        result = 31 * result + normalizedLevel.hashCode()
        return result
    }
}

/**
 * Streams 16kHz Mono 16-bit PCM from Android [AudioRecord] directly into a crash-safe WAV file,
 * performing periodic fsyncs and emitting ~30Hz level packets for waveform rendering and silence detection.
 */
public class AndroidAudioCaptureEngine(
    context: Context,
    private val preferredDeviceIdProvider: () -> Int?,
    private val onPreferredDeviceChanged: (Int?) -> Unit,
    private val onCaptureStopped: () -> Unit = {},
) : AudioCapturer {
    private val appContext: Context = context.applicationContext
    private val audioManager: AudioManager? =
        appContext.getSystemService(Context.AUDIO_SERVICE) as? AudioManager

    private val captureScope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val stateMutex: Mutex = Mutex()

    private val levelFlow: MutableSharedFlow<AudioLevelPacket> =
        MutableSharedFlow(
            replay = 0,
            extraBufferCapacity = 32,
            onBufferOverflow = BufferOverflow.DROP_OLDEST,
        )

    public val audioLevels: SharedFlow<AudioLevelPacket> = levelFlow.asSharedFlow()

    private var activeSession: ActiveCaptureSession? = null

    public fun listInputDevices(): List<AudioInputDevice> {
        val manager = audioManager ?: return emptyList()
        val devices = manager.getDevices(AudioManager.GET_DEVICES_INPUTS)
        return devices
            .filter { it.isSource }
            .map { info ->
                val typeLabel = describeDeviceType(info.type)
                val productName =
                    info.productName
                        ?.toString()
                        ?.trim()
                        .orEmpty()
                val displayName =
                    if (productName.isNotEmpty() && !productName.equals(Build.MODEL, ignoreCase = true)) {
                        "$productName ($typeLabel)"
                    } else {
                        typeLabel
                    }
                AudioInputDevice(
                    id = info.id,
                    name = displayName,
                    typeLabel = typeLabel,
                )
            }.distinctBy { it.id }
    }

    public fun resolvePreferredDeviceName(deviceId: Int? = preferredDeviceIdProvider()): String {
        if (deviceId == null) {
            return DEFAULT_MIC_NAME
        }
        return listInputDevices().firstOrNull { it.id == deviceId }?.name ?: DEFAULT_MIC_NAME
    }

    public suspend fun switchActiveInputDevice(deviceId: Int?): String =
        stateMutex.withLock {
            onPreferredDeviceChanged(deviceId)
            val resolvedInfo = findAudioDeviceInfo(deviceId)
            activeSession?.audioRecord?.setPreferredDevice(resolvedInfo)
            resolvedInfo?.let { info ->
                listInputDevices().firstOrNull { it.id == info.id }?.name
            } ?: DEFAULT_MIC_NAME
        }

    @SuppressLint("MissingPermission")
    override suspend fun startRecording(file: File): AudioCaptureStartInfo =
        stateMutex.withLock {
            if (activeSession != null) {
                stopActiveSessionLocked()
            }

            withContext(Dispatchers.IO) {
                val hasPermission =
                    ContextCompat.checkSelfPermission(appContext, Manifest.permission.RECORD_AUDIO) ==
                        PackageManager.PERMISSION_GRANTED
                if (!hasPermission) {
                    throw SecurityException("RECORD_AUDIO permission is required to start recording")
                }

                val minBufferBytes =
                    AudioRecord.getMinBufferSize(
                        WavFileHelper.DEFAULT_SAMPLE_RATE,
                        AudioFormat.CHANNEL_IN_MONO,
                        AudioFormat.ENCODING_PCM_16BIT,
                    )
                val bufferSizeBytes = maxOf(minBufferBytes, MIN_CAPTURE_BUFFER_BYTES) * 2

                val audioFormat =
                    AudioFormat
                        .Builder()
                        .setSampleRate(WavFileHelper.DEFAULT_SAMPLE_RATE)
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setChannelMask(AudioFormat.CHANNEL_IN_MONO)
                        .build()

                val audioRecord =
                    AudioRecord
                        .Builder()
                        .setAudioSource(MediaRecorder.AudioSource.VOICE_RECOGNITION)
                        .setAudioFormat(audioFormat)
                        .setBufferSizeInBytes(bufferSizeBytes)
                        .build()

                if (audioRecord.state != AudioRecord.STATE_INITIALIZED) {
                    audioRecord.release()
                    throw IllegalStateException("Failed to initialize AudioRecord at 16kHz Mono PCM16")
                }

                val preferredId = preferredDeviceIdProvider()
                val preferredInfo = findAudioDeviceInfo(preferredId)
                if (preferredInfo != null) {
                    audioRecord.setPreferredDevice(preferredInfo)
                }

                val micName =
                    preferredInfo?.let { info ->
                        listInputDevices().firstOrNull { it.id == info.id }?.name
                    } ?: resolvePreferredDeviceName(preferredId)

                file.parentFile?.mkdirs()
                val outputStream = FileOutputStream(file)
                try {
                    WavFileHelper.writePlaceholderHeader(
                        outputStream = outputStream,
                        sampleRate = WavFileHelper.DEFAULT_SAMPLE_RATE,
                        channels = WavFileHelper.DEFAULT_CHANNELS,
                        bitsPerSample = WavFileHelper.DEFAULT_BITS_PER_SAMPLE,
                    )
                    outputStream.fd.sync()
                } catch (t: Throwable) {
                    runCatching { outputStream.close() }
                    runCatching { audioRecord.release() }
                    throw t
                }

                val runningFlag = AtomicBoolean(true)
                val startNanos = System.nanoTime()

                try {
                    audioRecord.startRecording()
                } catch (t: Throwable) {
                    runCatching { outputStream.close() }
                    runCatching { audioRecord.release() }
                    throw t
                }

                val readerJob =
                    captureScope.launch {
                        streamPcmToWav(
                            audioRecord = audioRecord,
                            outputStream = outputStream,
                            runningFlag = runningFlag,
                            startNanos = startNanos,
                        )
                    }

                activeSession =
                    ActiveCaptureSession(
                        file = file,
                        audioRecord = audioRecord,
                        outputStream = outputStream,
                        runningFlag = runningFlag,
                        readerJob = readerJob,
                        startNanos = startNanos,
                    )

                AudioCaptureStartInfo(micDeviceName = micName)
            }
        }

    override suspend fun stopRecording(): AudioCaptureStopInfo =
        stateMutex.withLock {
            stopActiveSessionLocked()
        }

    override suspend fun cancelRecording(): AudioCaptureStopInfo =
        stateMutex.withLock {
            stopActiveSessionLocked()
        }

    private suspend fun stopActiveSessionLocked(): AudioCaptureStopInfo {
        val session = activeSession ?: return AudioCaptureStopInfo(durationSeconds = 0.0, fileSizeBytes = 0L)
        activeSession = null

        return try {
            session.runningFlag.set(false)
            runCatching { session.audioRecord.stop() }
            session.readerJob.join()

            withContext(Dispatchers.IO) {
                runCatching { session.audioRecord.release() }
                runCatching {
                    session.outputStream.flush()
                    session.outputStream.fd.sync()
                    session.outputStream.close()
                }

                val wavInfo = WavFileHelper.finalizeOrRepairHeader(session.file)
                val wallElapsed = ((System.nanoTime() - session.startNanos) / 1_000_000_000.0).coerceAtLeast(0.0)
                val duration = wavInfo?.durationSeconds?.takeIf { it > 0.0 } ?: wallElapsed
                val sizeBytes =
                    if (wavInfo != null && wavInfo.dataSizeBytes > 0L) {
                        session.file.length()
                    } else {
                        0L
                    }
                AudioCaptureStopInfo(
                    durationSeconds = duration,
                    fileSizeBytes = sizeBytes,
                )
            }
        } finally {
            onCaptureStopped()
        }
    }

    private fun streamPcmToWav(
        audioRecord: AudioRecord,
        outputStream: FileOutputStream,
        runningFlag: AtomicBoolean,
        startNanos: Long,
    ) {
        val shortBuffer = ShortArray(READ_CHUNK_SAMPLES)
        val byteBuffer = ByteArray(READ_CHUNK_SAMPLES * 2)
        var bytesSinceSync = 0
        var lastMeterEmitNanos = 0L

        while (runningFlag.get() && captureScope.isActive) {
            val samplesRead = audioRecord.read(shortBuffer, 0, shortBuffer.size)
            if (samplesRead <= 0) {
                if (samplesRead < 0) {
                    break
                }
                continue
            }

            val byteCount = samplesRead * 2
            for (i in 0 until samplesRead) {
                val sample = shortBuffer[i].toInt()
                byteBuffer[i * 2] = (sample and 0xFF).toByte()
                byteBuffer[i * 2 + 1] = ((sample ushr 8) and 0xFF).toByte()
            }

            try {
                outputStream.write(byteBuffer, 0, byteCount)
                bytesSinceSync += byteCount
                if (bytesSinceSync >= FSYNC_INTERVAL_BYTES) {
                    outputStream.flush()
                    outputStream.fd.sync()
                    bytesSinceSync = 0
                }
            } catch (_: Throwable) {
                break
            }

            val nowNanos = System.nanoTime()
            if (nowNanos - lastMeterEmitNanos >= METER_INTERVAL_NANOS) {
                lastMeterEmitNanos = nowNanos
                val packetSamples = shortBuffer.copyOf(samplesRead)
                val rmsDbfs = SilentMicWatchdog.computeRmsDbfs(packetSamples)
                val normalized = SilentMicWatchdog.normalizeLevel(rmsDbfs)
                val elapsedSeconds = ((nowNanos - startNanos) / 1_000_000_000.0).coerceAtLeast(0.0)
                levelFlow.tryEmit(
                    AudioLevelPacket(
                        pcm16Samples = packetSamples,
                        timestampSeconds = elapsedSeconds,
                        normalizedLevel = normalized,
                    ),
                )
            }
        }
    }

    private fun findAudioDeviceInfo(deviceId: Int?): AudioDeviceInfo? {
        if (deviceId == null) {
            return null
        }
        val manager = audioManager ?: return null
        return manager.getDevices(AudioManager.GET_DEVICES_INPUTS).firstOrNull { it.id == deviceId }
    }

    private fun describeDeviceType(type: Int): String =
        when {
            type == AudioDeviceInfo.TYPE_BUILTIN_MIC -> "內建麥克風"
            type == AudioDeviceInfo.TYPE_WIRED_HEADSET -> "有線耳機麥克風"
            type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO -> "藍牙麥克風"
            type == AudioDeviceInfo.TYPE_USB_DEVICE || type == AudioDeviceInfo.TYPE_USB_HEADSET -> "USB 麥克風"
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && type == AudioDeviceInfo.TYPE_BLE_HEADSET -> "藍牙 LE 耳機"
            else -> "外部音訊輸入"
        }

    private data class ActiveCaptureSession(
        val file: File,
        val audioRecord: AudioRecord,
        val outputStream: FileOutputStream,
        val runningFlag: AtomicBoolean,
        val readerJob: Job,
        val startNanos: Long,
    )

    public companion object {
        public const val DEFAULT_MIC_NAME: String = "系統預設麥克風"
        private const val MIN_CAPTURE_BUFFER_BYTES: Int = 4_096
        private const val READ_CHUNK_SAMPLES: Int = 1_024
        private const val FSYNC_INTERVAL_BYTES: Int = 16_000
        private const val METER_INTERVAL_NANOS: Long = 33_000_000L
    }
}
