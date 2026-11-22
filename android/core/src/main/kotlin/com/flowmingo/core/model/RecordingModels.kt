package com.flowmingo.core.model

import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.PrimitiveSerialDescriptor
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import java.time.Instant
import java.util.UUID

public object InstantIsoSerializer : KSerializer<Instant> {
    override val descriptor: SerialDescriptor =
        PrimitiveSerialDescriptor("java.time.Instant", PrimitiveKind.STRING)

    override fun serialize(
        encoder: Encoder,
        value: Instant,
    ) {
        encoder.encodeString(value.toString())
    }

    override fun deserialize(decoder: Decoder): Instant =
        java.time.OffsetDateTime
            .parse(decoder.decodeString())
            .toInstant()
}

@Serializable
public enum class RecordingStatus(
    public val rawValue: String,
) {
    @SerialName("recording")
    RECORDING("recording"),

    @SerialName("cancelledSaved")
    CANCELLED_SAVED("cancelledSaved"),

    @SerialName("recordedPending")
    RECORDED_PENDING("recordedPending"),

    @SerialName("transcribing")
    TRANSCRIBING("transcribing"),

    @SerialName("retryingScheduled")
    RETRYING_SCHEDULED("retryingScheduled"),

    @SerialName("failedActionRequired")
    FAILED_ACTION_REQUIRED("failedActionRequired"),

    @SerialName("completed")
    COMPLETED("completed"),
    ;

    public companion object {
        public fun fromRawValue(raw: String): RecordingStatus? = entries.firstOrNull { it.rawValue == raw }
    }
}

@Serializable
public enum class AudioFormat(
    public val rawValue: String,
) {
    @SerialName("wav")
    WAV("wav"),

    @SerialName("m4a")
    M4A("m4a"),

    @SerialName("caf")
    CAF("caf"),
    ;

    public val mimeType: String
        get() =
            when (this) {
                WAV -> "audio/wav"
                M4A -> "audio/mp4"
                CAF -> "audio/x-caf"
            }

    public val fileExtension: String
        get() = rawValue

    public companion object {
        public fun fromRawValue(raw: String): AudioFormat? =
            entries.firstOrNull { it.rawValue.equals(raw, ignoreCase = true) }
    }
}

@Serializable
public enum class TranscriptionErrorKind(
    public val rawValue: String,
) {
    @SerialName("networkOffline")
    NETWORK_OFFLINE("networkOffline"),

    @SerialName("timeout")
    TIMEOUT("timeout"),

    @SerialName("rateLimited")
    RATE_LIMITED("rateLimited"),

    @SerialName("serverError")
    SERVER_ERROR("serverError"),

    @SerialName("authInvalid")
    AUTH_INVALID("authInvalid"),

    @SerialName("quotaExceeded")
    QUOTA_EXCEEDED("quotaExceeded"),

    @SerialName("audioCorrupted")
    AUDIO_CORRUPTED("audioCorrupted"),

    @SerialName("invalidResponse")
    INVALID_RESPONSE("invalidResponse"),

    @SerialName("unknown")
    UNKNOWN("unknown"),
    ;

    public val isRetryable: Boolean
        get() =
            when (this) {
                NETWORK_OFFLINE,
                TIMEOUT,
                RATE_LIMITED,
                SERVER_ERROR,
                INVALID_RESPONSE,
                UNKNOWN,
                -> true

                AUTH_INVALID,
                QUOTA_EXCEEDED,
                AUDIO_CORRUPTED,
                -> false
            }

    public val userFacingSummary: String
        get() =
            when (this) {
                NETWORK_OFFLINE -> "目前離線，已保存音檔並將於恢復連線後自動補送。"
                TIMEOUT -> "轉錄逾時，已保存音檔並排程自動重試。"
                RATE_LIMITED -> "請求頻率受限，已保存音檔並排程自動重試。"
                SERVER_ERROR -> "AI 服務暫時異常，已保存音檔並排程自動重試。"
                AUTH_INVALID -> "API Key 無效或已過期，請前往設定更新後重新送出。"
                QUOTA_EXCEEDED -> "API 額度不足，請檢查帳單與配額後重新送出。"
                AUDIO_CORRUPTED -> "音檔損毀或無有效內容，請檢查麥克風設定。"
                INVALID_RESPONSE -> "回傳格式異常，已保存音檔並排程自動重試。"
                UNKNOWN -> "發生未知錯誤，已保存音檔並排程自動重試。"
            }

    public companion object {
        public fun fromRawValue(raw: String): TranscriptionErrorKind? = entries.firstOrNull { it.rawValue == raw }
    }
}

@Serializable
public enum class SyncStatus(
    public val rawValue: String,
) {
    @SerialName("localOnly")
    LOCAL_ONLY("localOnly"),

    @SerialName("pendingUpload")
    PENDING_UPLOAD("pendingUpload"),

    @SerialName("synced")
    SYNCED("synced"),
    ;

    public companion object {
        public fun fromRawValue(raw: String): SyncStatus? = entries.firstOrNull { it.rawValue == raw }
    }
}

public enum class AudioDeletionMode {
    RECORD_AND_AUDIO,
    AUDIO_ONLY,
}

@Serializable
public data class RecordingRecord(
    val id: String = UUID.randomUUID().toString(),
    @Serializable(with = InstantIsoSerializer::class)
    val createdAt: Instant = Instant.now(),
    @Serializable(with = InstantIsoSerializer::class)
    val updatedAt: Instant = Instant.now(),
    val status: RecordingStatus = RecordingStatus.RECORDING,
    val audioRelativePath: String? = null,
    val audioFormat: AudioFormat? = null,
    val audioSizeBytes: Long = 0L,
    val durationSeconds: Double = 0.0,
    val rawTranscript: String? = null,
    val polishedText: String? = null,
    val detectedLanguages: List<String> = emptyList(),
    val errorKind: TranscriptionErrorKind? = null,
    val errorMessage: String? = null,
    val retryCount: Int = 0,
    @Serializable(with = InstantIsoSerializer::class)
    val nextRetryAt: Instant? = null,
    val micDeviceName: String? = null,
    val targetAppBundleId: String? = null,
    val providerId: String? = null,
    val latencyMs: Int? = null,
    val syncStatus: SyncStatus = SyncStatus.LOCAL_ONLY,
)

@Serializable
public data class DictionaryEntry(
    val id: String = UUID.randomUUID().toString(),
    val term: String,
    val hints: List<String> = emptyList(),
    val note: String? = null,
    val enabled: Boolean = true,
    @Serializable(with = InstantIsoSerializer::class)
    val createdAt: Instant = Instant.now(),
    @Serializable(with = InstantIsoSerializer::class)
    val updatedAt: Instant = Instant.now(),
    @Serializable(with = InstantIsoSerializer::class)
    val deletedAt: Instant? = null,
    val syncStatus: SyncStatus = SyncStatus.LOCAL_ONLY,
)

@Serializable
public data class TranscriptionResult(
    val rawTranscript: String,
    val polishedText: String,
    val detectedLanguages: List<String>,
    val providerId: String,
    val latencyMs: Int,
)

public data class TranscriptionRequest(
    val audioData: ByteArray,
    val audioFormat: AudioFormat,
    val dictionaryEntries: List<DictionaryEntry> = emptyList(),
    val apiKey: String,
) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is TranscriptionRequest) return false
        return audioData.contentEquals(other.audioData) &&
            audioFormat == other.audioFormat &&
            dictionaryEntries == other.dictionaryEntries &&
            apiKey == other.apiKey
    }

    override fun hashCode(): Int {
        var result = audioData.contentHashCode()
        result = 31 * result + audioFormat.hashCode()
        result = 31 * result + dictionaryEntries.hashCode()
        result = 31 * result + apiKey.hashCode()
        return result
    }
}

public class TranscriptionError(
    public val kind: TranscriptionErrorKind,
    override val message: String,
    public val httpStatusCode: Int? = null,
) : Exception(message) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is TranscriptionError) return false
        return kind == other.kind && message == other.message && httpStatusCode == other.httpStatusCode
    }

    override fun hashCode(): Int {
        var result = kind.hashCode()
        result = 31 * result + message.hashCode()
        result = 31 * result + (httpStatusCode ?: 0)
        return result
    }

    override fun toString(): String = "TranscriptionError(kind=$kind, message=$message, httpStatusCode=$httpStatusCode)"
}

public data class FocusContext(
    val isTextInputFocused: Boolean,
    val appBundleId: String? = null,
)

public data class AudioCaptureStartInfo(
    val micDeviceName: String? = null,
)

public data class AudioCaptureStopInfo(
    val durationSeconds: Double,
    val fileSizeBytes: Long,
)

public sealed interface HUDState {
    public data object Idle : HUDState

    public data class Recording(
        val recordId: String,
        val micDeviceName: String?,
        val silentWarning: Boolean,
    ) : HUDState

    public data class Transcribing(
        val recordId: String,
    ) : HUDState

    public data class Retrying(
        val recordId: String,
        val errorKind: TranscriptionErrorKind,
        val errorMessage: String,
        val nextRetryAt: Instant?,
    ) : HUDState

    public data class ActionRequired(
        val recordId: String,
        val errorKind: TranscriptionErrorKind,
        val errorMessage: String,
    ) : HUDState

    public data class Completed(
        val recordId: String,
    ) : HUDState
}

public sealed interface DeliveryEvent {
    public data class Pasted(
        val record: RecordingRecord,
    ) : DeliveryEvent

    public data class ShowCopyPopup(
        val record: RecordingRecord,
    ) : DeliveryEvent

    public data class ShowDelayedNotification(
        val record: RecordingRecord,
    ) : DeliveryEvent

    public data object CancelledDiscarded : DeliveryEvent

    public data class CancelledSaved(
        val record: RecordingRecord,
    ) : DeliveryEvent

    public data class TranscriptionScheduledForRetry(
        val record: RecordingRecord,
        val errorKind: TranscriptionErrorKind,
    ) : DeliveryEvent

    public data class TranscriptionActionRequired(
        val record: RecordingRecord,
        val errorKind: TranscriptionErrorKind,
    ) : DeliveryEvent
}
