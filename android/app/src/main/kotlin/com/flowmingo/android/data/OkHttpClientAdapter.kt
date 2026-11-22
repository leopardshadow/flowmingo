package com.flowmingo.android.data

import com.flowmingo.core.model.TranscriptionRequest
import com.flowmingo.core.model.TranscriptionResult
import com.flowmingo.core.provider.GeminiAudioProvider
import com.flowmingo.core.provider.HttpClientAdapter
import com.flowmingo.core.provider.HttpRequestData
import com.flowmingo.core.provider.HttpResponseData
import com.flowmingo.core.provider.TranscriptionProvider
import kotlinx.coroutines.suspendCancellableCoroutine
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

public sealed interface ConnectionTestResult {
    public data class Success(
        val model: String,
        val latencyMs: Long,
    ) : ConnectionTestResult

    public data class Failure(
        val message: String,
    ) : ConnectionTestResult
}

/**
 * OkHttp-backed [HttpClientAdapter] for Android using cancellable asynchronous calls
 * so coroutine cancellation immediately aborts in-flight HTTP requests.
 */
public class OkHttpClientAdapter(
    private val baseClient: OkHttpClient = OkHttpClient(),
) : HttpClientAdapter {
    override suspend fun send(request: HttpRequestData): HttpResponseData {
        val timeoutMs = request.timeoutMillis.coerceAtLeast(1_000L)
        val callClient =
            baseClient
                .newBuilder()
                .connectTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .readTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .writeTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .callTimeout(timeoutMs, TimeUnit.MILLISECONDS)
                .build()

        val builder = Request.Builder().url(request.url)
        var contentTypeHeader: String? = null
        for ((key, value) in request.headers) {
            builder.addHeader(key, value)
            if (key.equals("Content-Type", ignoreCase = true)) {
                contentTypeHeader = value
            }
        }

        val method = request.method.uppercase()
        if (method == "GET" || method == "HEAD") {
            builder.method(method, null)
        } else {
            val mediaType = contentTypeHeader?.toMediaTypeOrNull()
            builder.method(method, request.body.toRequestBody(mediaType))
        }

        val call = callClient.newCall(builder.build())
        return suspendCancellableCoroutine { continuation ->
            continuation.invokeOnCancellation {
                call.cancel()
            }
            call.enqueue(
                object : Callback {
                    override fun onFailure(
                        call: Call,
                        e: IOException,
                    ) {
                        if (continuation.isActive) {
                            continuation.resumeWithException(e)
                        }
                    }

                    override fun onResponse(
                        call: Call,
                        response: Response,
                    ) {
                        try {
                            val responseData =
                                response.use { resp ->
                                    val bytes = resp.body?.bytes() ?: ByteArray(0)
                                    val responseHeaders =
                                        buildMap<String, String> {
                                            for (i in 0 until resp.headers.size) {
                                                put(resp.headers.name(i), resp.headers.value(i))
                                            }
                                        }
                                    HttpResponseData(
                                        statusCode = resp.code,
                                        body = bytes,
                                        headers = responseHeaders,
                                    )
                                }
                            if (continuation.isActive) {
                                continuation.resume(responseData)
                            }
                        } catch (t: Throwable) {
                            if (continuation.isActive) {
                                continuation.resumeWithException(t)
                            }
                        }
                    }
                },
            )
        }
    }

    public suspend fun testGeminiConnection(
        apiKey: String,
        model: String,
        baseUrl: String = GeminiAudioProvider.DEFAULT_BASE_URL,
    ): ConnectionTestResult {
        val cleanedKey = apiKey.trim()
        if (cleanedKey.isEmpty()) {
            return ConnectionTestResult.Failure("請先輸入 Gemini API Key")
        }
        val cleanedModel = model.trim().ifEmpty { GeminiAudioProvider.DEFAULT_MODEL }
        val url = "${baseUrl.trimEnd('/')}/v1beta/models/$cleanedModel"
        val startNanos = System.nanoTime()

        return try {
            val response =
                send(
                    HttpRequestData(
                        url = url,
                        method = "GET",
                        headers = mapOf("x-goog-api-key" to cleanedKey),
                        timeoutMillis = 15_000L,
                    ),
                )
            val latencyMs = ((System.nanoTime() - startNanos) / 1_000_000L).coerceAtLeast(0L)
            if (response.statusCode in 200..299) {
                ConnectionTestResult.Success(model = cleanedModel, latencyMs = latencyMs)
            } else {
                val bodyText = if (response.body.isEmpty()) null else String(response.body, Charsets.UTF_8)
                val mapped = GeminiAudioProvider.mapHttpStatus(response.statusCode, bodyText)
                ConnectionTestResult.Failure("${mapped.kind.userFacingSummary} (HTTP ${response.statusCode})")
            }
        } catch (t: Throwable) {
            val mapped = GeminiAudioProvider.mapTransportError(t)
            ConnectionTestResult.Failure(mapped.kind.userFacingSummary)
        }
    }
}

/**
 * Resolves the active Gemini model dynamically on each transcription call so model changes apply immediately.
 */
public class DynamicGeminiProvider(
    private val modelProvider: () -> String,
    private val httpClient: HttpClientAdapter,
    private val baseUrl: String = GeminiAudioProvider.DEFAULT_BASE_URL,
) : TranscriptionProvider {
    override val providerId: String = "gemini-flash"

    override suspend fun transcribe(request: TranscriptionRequest): TranscriptionResult {
        val selectedModel = modelProvider().trim().ifEmpty { GeminiAudioProvider.DEFAULT_MODEL }
        val delegate =
            GeminiAudioProvider(
                model = selectedModel,
                baseUrl = baseUrl,
                httpClient = httpClient,
            )
        return delegate.transcribe(request)
    }
}
