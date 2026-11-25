package com.flowmingo.core.provider

import com.flowmingo.core.model.TranscriptionError
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.model.TranscriptionRequest
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.prompt.PromptBuilder
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.delay
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import java.io.IOException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.util.Base64

public interface TranscriptionProvider {
    public val providerId: String

    public suspend fun transcribe(request: TranscriptionRequest): TranscriptionResult
}

public data class HttpRequestData(
    val url: String,
    val method: String = "POST",
    val headers: Map<String, String> = emptyMap(),
    val body: ByteArray = ByteArray(0),
    val timeoutMillis: Long = 45_000L,
) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is HttpRequestData) return false
        return url == other.url &&
            method == other.method &&
            headers == other.headers &&
            body.contentEquals(other.body) &&
            timeoutMillis == other.timeoutMillis
    }

    override fun hashCode(): Int {
        var result = url.hashCode()
        result = 31 * result + method.hashCode()
        result = 31 * result + headers.hashCode()
        result = 31 * result + body.contentHashCode()
        result = 31 * result + timeoutMillis.hashCode()
        return result
    }
}

public data class HttpResponseData(
    val statusCode: Int,
    val body: ByteArray,
    val headers: Map<String, String> = emptyMap(),
) {
    public fun headerIgnoreCase(name: String): String? =
        headers.entries.firstOrNull { it.key.equals(name, ignoreCase = true) }?.value

    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is HttpResponseData) return false
        return statusCode == other.statusCode &&
            body.contentEquals(other.body) &&
            headers == other.headers
    }

    override fun hashCode(): Int {
        var result = statusCode
        result = 31 * result + body.contentHashCode()
        result = 31 * result + headers.hashCode()
        return result
    }
}

public interface HttpClientAdapter {
    public suspend fun send(request: HttpRequestData): HttpResponseData
}

public data class GeminiResiliencePolicy(
    val sameModelRetryDelaysMillis: List<Long> = listOf(400L),
    val fallbackDelayMillis: Long = 800L,
    val timeoutFallbackDelayMillis: Long = 200L,
    val fallbackModels: List<String>? = null,
) {
    public fun resolvedFallbackModels(primaryModel: String): List<String> {
        val normalizedPrimary = primaryModel.trim().lowercase()
        val candidates = fallbackModels ?: defaultFallbackModels(primaryModel)
        return candidates
            .map { it.trim() }
            .filter { it.isNotEmpty() && it.lowercase() != normalizedPrimary }
    }

    public companion object {
        public val DEFAULT: GeminiResiliencePolicy = GeminiResiliencePolicy()

        public val DISABLED: GeminiResiliencePolicy =
            GeminiResiliencePolicy(
                sameModelRetryDelaysMillis = emptyList(),
                fallbackDelayMillis = 0L,
                timeoutFallbackDelayMillis = 0L,
                fallbackModels = emptyList(),
            )

        public fun defaultFallbackModels(primaryModel: String): List<String> =
            if (primaryModel.trim().lowercase() == "gemini-2.5-flash-lite") {
                listOf("gemini-3.5-flash-lite")
            } else {
                listOf("gemini-2.5-flash-lite")
            }
    }
}

/**
 * Single-pass multimodal Gemini Flash transcription and writing-polish provider.
 */
@OptIn(ExperimentalSerializationApi::class)
public class GeminiAudioProvider(
    public val model: String = DEFAULT_MODEL,
    public val baseUrl: String = DEFAULT_BASE_URL,
    public val timeoutMillis: Long = DEFAULT_TIMEOUT_MILLIS,
    public val disableThinking: Boolean = true,
    public val promptBuilder: PromptBuilder = PromptBuilder(),
    private val httpClient: HttpClientAdapter,
    public val resiliencePolicy: GeminiResiliencePolicy = GeminiResiliencePolicy.DEFAULT,
) : TranscriptionProvider {
    override val providerId: String = "gemini-flash"

    private val json: Json =
        Json {
            ignoreUnknownKeys = true
            explicitNulls = false
        }

    public fun buildHttpRequest(request: TranscriptionRequest): HttpRequestData =
        buildHttpRequest(request = request, targetModel = model, forceLowThinking = false)

    private fun buildHttpRequest(
        request: TranscriptionRequest,
        targetModel: String,
        forceLowThinking: Boolean,
    ): HttpRequestData {
        val trimmedBase = baseUrl.trimEnd('/')
        val endpointUrl = "$trimmedBase/v1beta/models/$targetModel:generateContent"
        val systemPrompt = promptBuilder.buildSystemPrompt(request.dictionaryEntries)
        val responseSchema = promptBuilder.buildResponseSchema()
        val base64Audio = Base64.getEncoder().encodeToString(request.audioData)
        val thinkingConfig = buildThinkingConfig(targetModel, forceLowThinking)
        val temperature = if (usesLegacySamplingParameters(targetModel)) 0.1 else null

        val payload =
            GeminiGenerateContentRequest(
                systemInstruction = GeminiContent(parts = listOf(GeminiPart(text = systemPrompt))),
                contents =
                    listOf(
                        GeminiContent(
                            role = "user",
                            parts =
                                listOf(
                                    GeminiPart(
                                        inlineData =
                                            GeminiInlineData(
                                                mimeType = request.audioFormat.mimeType,
                                                data = base64Audio,
                                            ),
                                    ),
                                    GeminiPart(text = "請依系統規則將此音檔轉錄為原始逐字稿與書面整理結果。"),
                                ),
                        ),
                    ),
                generationConfig =
                    GeminiGenerationConfig(
                        responseMimeType = "application/json",
                        temperature = temperature,
                        responseSchema = responseSchema,
                        thinkingConfig = thinkingConfig,
                    ),
            )

        val encodedBody = json.encodeToString(payload).toByteArray(Charsets.UTF_8)
        return HttpRequestData(
            url = endpointUrl,
            method = "POST",
            headers =
                mapOf(
                    "Content-Type" to "application/json",
                    "x-goog-api-key" to request.apiKey,
                ),
            body = encodedBody,
            timeoutMillis = timeoutMillis,
        )
    }

    public fun parseResponse(
        body: ByteArray,
        latencyMs: Int,
    ): TranscriptionResult {
        val rawBody = String(body, Charsets.UTF_8)
        val envelope =
            try {
                json.decodeFromString<GeminiGenerateContentResponse>(rawBody)
            } catch (e: Exception) {
                throw TranscriptionError(
                    kind = TranscriptionErrorKind.INVALID_RESPONSE,
                    message = "Failed to decode Gemini response envelope: ${e.message}",
                )
            }

        val text =
            envelope.candidates
                ?.firstOrNull()
                ?.content
                ?.parts
                ?.firstOrNull { it.thought != true && it.text != null }
                ?.text
                ?: throw TranscriptionError(
                    kind = TranscriptionErrorKind.INVALID_RESPONSE,
                    message = "Gemini response contained no JSON text payload",
                )

        val output =
            try {
                json.decodeFromString<GeminiStructuredDictationOutput>(text)
            } catch (e: Exception) {
                throw TranscriptionError(
                    kind = TranscriptionErrorKind.INVALID_RESPONSE,
                    message = "Failed to decode structured dictation JSON: ${e.message}",
                )
            }

        return TranscriptionResult(
            rawTranscript = output.rawTranscript,
            polishedText = output.polishedText,
            detectedLanguages = output.detectedLanguages,
            providerId = providerId,
            latencyMs = latencyMs.coerceAtLeast(0),
        )
    }

    override suspend fun transcribe(request: TranscriptionRequest): TranscriptionResult {
        var lastError: TranscriptionError =
            try {
                return sendAttempt(request, model)
            } catch (e: TranscriptionError) {
                e
            }

        if (!isInFlightRetryable(lastError)) {
            throw lastError
        }

        if (lastError.kind != TranscriptionErrorKind.TIMEOUT) {
            for (delayMillis in resiliencePolicy.sameModelRetryDelaysMillis) {
                if (delayMillis > 0L) {
                    delay(delayMillis)
                }
                try {
                    return sendAttempt(request, model)
                } catch (e: TranscriptionError) {
                    lastError = e
                    if (!isInFlightRetryable(lastError)) {
                        throw lastError
                    }
                    if (lastError.kind == TranscriptionErrorKind.TIMEOUT) {
                        break
                    }
                }
            }
        }

        for (fallbackModel in resiliencePolicy.resolvedFallbackModels(model)) {
            val delayMillis =
                if (lastError.kind == TranscriptionErrorKind.TIMEOUT) {
                    resiliencePolicy.timeoutFallbackDelayMillis
                } else {
                    resiliencePolicy.fallbackDelayMillis
                }
            if (delayMillis > 0L) {
                delay(delayMillis)
            }
            try {
                return sendAttempt(request, fallbackModel)
            } catch (e: TranscriptionError) {
                lastError = e
                if (!isInFlightRetryable(lastError)) {
                    throw lastError
                }
            }
        }

        throw lastError
    }

    private suspend fun sendAttempt(
        request: TranscriptionRequest,
        targetModel: String,
    ): TranscriptionResult =
        try {
            sendSingleRequest(request, targetModel, forceLowThinking = false)
        } catch (e: TranscriptionError) {
            if (e.httpStatusCode == 400 && isUnsupportedMinimalThinkingBody(e.message.lowercase())) {
                sendSingleRequest(request, targetModel, forceLowThinking = true)
            } else {
                throw e
            }
        }

    private suspend fun sendSingleRequest(
        request: TranscriptionRequest,
        targetModel: String,
        forceLowThinking: Boolean,
    ): TranscriptionResult {
        val startNanos = System.nanoTime()
        val httpRequest = buildHttpRequest(request, targetModel, forceLowThinking)

        val response =
            try {
                httpClient.send(httpRequest)
            } catch (e: CancellationException) {
                if (e is TimeoutCancellationException) {
                    throw mapTransportError(e)
                }
                throw e
            } catch (t: Throwable) {
                throw mapTransportError(t)
            }

        val latencyMs = ((System.nanoTime() - startNanos) / 1_000_000L).toInt().coerceAtLeast(0)
        if (response.statusCode !in 200..299) {
            val bodyText = if (response.body.isEmpty()) null else String(response.body, Charsets.UTF_8)
            throw mapHttpStatus(response.statusCode, bodyText)
        }

        return parseResponse(response.body, latencyMs)
    }

    private fun buildThinkingConfig(
        targetModel: String,
        forceLowThinking: Boolean,
    ): GeminiThinkingConfig? {
        if (!disableThinking) {
            return null
        }
        val lowerModel = targetModel.lowercase()
        return when {
            lowerModel.contains("2.5") || lowerModel.contains("thinking") ->
                GeminiThinkingConfig(thinkingBudget = 0, thinkingLevel = null)

            lowerModel.contains("gemini-3") || lowerModel.contains("gemini-4") ->
                GeminiThinkingConfig(
                    thinkingBudget = null,
                    thinkingLevel = if (forceLowThinking) "low" else "minimal",
                )

            else -> null
        }
    }

    private fun usesLegacySamplingParameters(targetModel: String): Boolean {
        val lowerModel = targetModel.lowercase()
        return lowerModel.contains("gemini-2") || lowerModel.contains("gemini-1")
    }

    public companion object {
        public const val DEFAULT_MODEL: String = "gemini-3.5-flash-lite"
        public const val DEFAULT_BASE_URL: String = "https://generativelanguage.googleapis.com"
        public const val DEFAULT_TIMEOUT_MILLIS: Long = 45_000L

        private fun isInFlightRetryable(error: TranscriptionError): Boolean =
            when (error.kind) {
                TranscriptionErrorKind.SERVER_ERROR,
                TranscriptionErrorKind.RATE_LIMITED,
                TranscriptionErrorKind.TIMEOUT,
                -> true

                else -> false
            }

        private fun isUnsupportedMinimalThinkingBody(lowerBody: String): Boolean {
            val mentionsThinking = lowerBody.contains("thinking")
            val mentionsRejection =
                lowerBody.contains("minimal") ||
                    lowerBody.contains("not supported") ||
                    lowerBody.contains("unsupported")
            return mentionsThinking && mentionsRejection
        }

        public fun mapHttpStatus(
            statusCode: Int,
            responseBody: String? = null,
        ): TranscriptionError {
            val snippet = responseBody?.take(240) ?: "HTTP $statusCode"
            val lowerBody = responseBody.orEmpty().lowercase()

            return when (statusCode) {
                400 ->
                    when {
                        isAuthInvalidBody(lowerBody) ->
                            TranscriptionError(TranscriptionErrorKind.AUTH_INVALID, snippet, statusCode)

                        isUnsupportedAudioBody(lowerBody) ->
                            TranscriptionError(TranscriptionErrorKind.AUDIO_CORRUPTED, snippet, statusCode)

                        else ->
                            TranscriptionError(TranscriptionErrorKind.INVALID_RESPONSE, snippet, statusCode)
                    }

                401 -> TranscriptionError(TranscriptionErrorKind.AUTH_INVALID, snippet, statusCode)

                403 ->
                    if (isQuotaExhaustedBody(lowerBody)) {
                        TranscriptionError(TranscriptionErrorKind.QUOTA_EXCEEDED, snippet, statusCode)
                    } else {
                        TranscriptionError(TranscriptionErrorKind.AUTH_INVALID, snippet, statusCode)
                    }

                429 ->
                    if (isQuotaExhaustedBody(lowerBody)) {
                        TranscriptionError(TranscriptionErrorKind.QUOTA_EXCEEDED, snippet, statusCode)
                    } else {
                        TranscriptionError(TranscriptionErrorKind.RATE_LIMITED, snippet, statusCode)
                    }

                in 500..599 -> TranscriptionError(TranscriptionErrorKind.SERVER_ERROR, snippet, statusCode)

                else -> TranscriptionError(TranscriptionErrorKind.UNKNOWN, snippet, statusCode)
            }
        }

        public fun mapTransportError(throwable: Throwable): TranscriptionError {
            if (throwable is TranscriptionError) {
                return throwable
            }
            val message = throwable.message ?: throwable::class.simpleName ?: "Transport error"
            return when (throwable) {
                is SocketTimeoutException,
                is TimeoutCancellationException,
                -> TranscriptionError(TranscriptionErrorKind.TIMEOUT, message)

                is UnknownHostException,
                is ConnectException,
                is NoRouteToHostException,
                is SocketException,
                -> TranscriptionError(TranscriptionErrorKind.NETWORK_OFFLINE, message)

                is IOException -> {
                    val lower = message.lowercase()
                    if (lower.contains("timeout") || lower.contains("timed out")) {
                        TranscriptionError(TranscriptionErrorKind.TIMEOUT, message)
                    } else {
                        TranscriptionError(TranscriptionErrorKind.NETWORK_OFFLINE, message)
                    }
                }

                else -> TranscriptionError(TranscriptionErrorKind.UNKNOWN, message)
            }
        }

        private fun isAuthInvalidBody(lowerBody: String): Boolean {
            if (lowerBody.contains("api_key_invalid") ||
                lowerBody.contains("api key not valid") ||
                lowerBody.contains("unauthenticated") ||
                lowerBody.contains("permission_denied")
            ) {
                return true
            }
            return lowerBody.contains("invalid_argument") && lowerBody.contains("api key")
        }

        private fun isQuotaExhaustedBody(lowerBody: String): Boolean =
            lowerBody.contains("exceeded your current quota") ||
                lowerBody.contains("quota exceeded") ||
                lowerBody.contains("quotaexceeded") ||
                lowerBody.contains("billing") ||
                lowerBody.contains("daily limit") ||
                (lowerBody.contains("quota") && lowerBody.contains("project"))

        private fun isUnsupportedAudioBody(lowerBody: String): Boolean =
            lowerBody.contains("unsupported") &&
                (lowerBody.contains("mime") || lowerBody.contains("audio") || lowerBody.contains("format"))
    }
}

@Serializable
private data class GeminiGenerateContentRequest(
    val systemInstruction: GeminiContent,
    val contents: List<GeminiContent>,
    val generationConfig: GeminiGenerationConfig,
)

@Serializable
private data class GeminiContent(
    val role: String? = null,
    val parts: List<GeminiPart>,
)

@Serializable
private data class GeminiPart(
    val text: String? = null,
    val inlineData: GeminiInlineData? = null,
)

@Serializable
private data class GeminiInlineData(
    val mimeType: String,
    val data: String,
)

@Serializable
private data class GeminiThinkingConfig(
    val thinkingBudget: Int? = null,
    val thinkingLevel: String? = null,
)

@Serializable
private data class GeminiGenerationConfig(
    val responseMimeType: String,
    val temperature: Double? = null,
    val responseSchema: JsonObject,
    val thinkingConfig: GeminiThinkingConfig? = null,
)

@Serializable
private data class GeminiGenerateContentResponse(
    val candidates: List<GeminiCandidate>? = null,
)

@Serializable
private data class GeminiCandidate(
    val content: GeminiResponseContent? = null,
)

@Serializable
private data class GeminiResponseContent(
    val parts: List<GeminiResponsePart>? = null,
)

@Serializable
private data class GeminiResponsePart(
    val text: String? = null,
    val thought: Boolean? = null,
)

@Serializable
private data class GeminiStructuredDictationOutput(
    @SerialName("raw_transcript")
    val rawTranscript: String,
    @SerialName("polished_text")
    val polishedText: String,
    @SerialName("detected_languages")
    val detectedLanguages: List<String>,
)
