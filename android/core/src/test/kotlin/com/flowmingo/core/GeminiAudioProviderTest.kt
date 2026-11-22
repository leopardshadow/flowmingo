package com.flowmingo.core.provider

import com.flowmingo.core.model.AudioFormat
import com.flowmingo.core.model.DictionaryEntry
import com.flowmingo.core.model.TranscriptionError
import com.flowmingo.core.model.TranscriptionErrorKind
import com.flowmingo.core.model.TranscriptionRequest
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.net.SocketTimeoutException
import java.net.UnknownHostException

class GeminiAudioProviderTest {
    private val json = Json { ignoreUnknownKeys = true }

    private fun stubClient(handler: suspend (HttpRequestData) -> HttpResponseData): HttpClientAdapter =
        object : HttpClientAdapter {
            override suspend fun send(request: HttpRequestData): HttpResponseData = handler(request)
        }

    @Test
    fun `default model is gemini-3_5-flash-lite with minimal thinkingLevel and no legacy temperature`() {
        val provider = GeminiAudioProvider(httpClient = stubClient { HttpResponseData(200, ByteArray(0)) })
        assertEquals("gemini-3.5-flash-lite", provider.model)

        val requestData =
            provider.buildHttpRequest(
                TranscriptionRequest(
                    audioData = "hello-wav".toByteArray(),
                    audioFormat = AudioFormat.WAV,
                    dictionaryEntries = listOf(DictionaryEntry(term = "Flowmingo", hints = listOf("佛羅明哥"))),
                    apiKey = "test-api-key",
                ),
            )

        assertTrue(requestData.url.endsWith("/v1beta/models/gemini-3.5-flash-lite:generateContent"))
        assertEquals("test-api-key", requestData.headers["x-goog-api-key"])
        assertEquals("application/json", requestData.headers["Content-Type"])

        val body = json.parseToJsonElement(String(requestData.body, Charsets.UTF_8)).jsonObject
        val genConfig = body["generationConfig"]?.jsonObject
        assertEquals("application/json", genConfig?.get("responseMimeType")?.jsonPrimitive?.content)
        assertNull(genConfig?.get("temperature"))
        assertEquals(
            "minimal",
            genConfig
                ?.get("thinkingConfig")
                ?.jsonObject
                ?.get("thinkingLevel")
                ?.jsonPrimitive
                ?.content,
        )
        assertNull(genConfig?.get("thinkingConfig")?.jsonObject?.get("thinkingBudget"))

        val inlineData =
            body["contents"]
                ?.jsonArray
                ?.get(0)
                ?.jsonObject
                ?.get("parts")
                ?.jsonArray
                ?.get(0)
                ?.jsonObject
                ?.get("inlineData")
                ?.jsonObject
        assertEquals("audio/wav", inlineData?.get("mimeType")?.jsonPrimitive?.content)
        assertTrue(
            inlineData
                ?.get("data")
                ?.jsonPrimitive
                ?.content
                ?.isNotBlank() == true,
        )
    }

    @Test
    fun `model-aware thinkingConfig uses low for gemini-3_8 and thinkingBudget 0 with temperature for gemini-2_5`() {
        val req =
            TranscriptionRequest(
                audioData = byteArrayOf(1, 2, 3),
                audioFormat = AudioFormat.M4A,
                apiKey = "key",
            )

        val g38 =
            GeminiAudioProvider(
                model = "gemini-3.8-flash",
                httpClient = stubClient { HttpResponseData(200, ByteArray(0)) },
            )
        val g38Body = json.parseToJsonElement(String(g38.buildHttpRequest(req).body)).jsonObject
        val g38Config = g38Body["generationConfig"]?.jsonObject
        assertEquals(
            "low",
            g38Config
                ?.get("thinkingConfig")
                ?.jsonObject
                ?.get("thinkingLevel")
                ?.jsonPrimitive
                ?.content,
        )
        assertNull(g38Config?.get("temperature"))

        val g25 =
            GeminiAudioProvider(
                model = "gemini-2.5-flash-lite",
                httpClient = stubClient { HttpResponseData(200, ByteArray(0)) },
            )
        val g25Body = json.parseToJsonElement(String(g25.buildHttpRequest(req).body)).jsonObject
        val g25Config = g25Body["generationConfig"]?.jsonObject
        assertEquals(
            "0",
            g25Config
                ?.get("thinkingConfig")
                ?.jsonObject
                ?.get("thinkingBudget")
                ?.jsonPrimitive
                ?.content,
        )
        assertNull(g25Config?.get("thinkingConfig")?.jsonObject?.get("thinkingLevel"))
        assertEquals("0.1", g25Config?.get("temperature")?.jsonPrimitive?.content)
    }

    @Test
    fun `parseResponse skips thought parts and decodes structured JSON`() =
        runTest {
            val responseJson =
                """
                {
                  "candidates": [
                    {
                      "content": {
                        "parts": [
                          { "thought": true, "text": "Internal reasoning trace..." },
                          {
                            "text": "{\"raw_transcript\":\"呃 測試 Flowmingo\",\"polished_text\":\"測試 Flowmingo。\",\"detected_languages\":[\"zh-TW\",\"en\"]}"
                          }
                        ]
                      }
                    }
                  ]
                }
                """.trimIndent()

            val provider =
                GeminiAudioProvider(
                    httpClient = stubClient { HttpResponseData(200, responseJson.toByteArray()) },
                )

            val result =
                provider.transcribe(
                    TranscriptionRequest(
                        audioData = byteArrayOf(1, 2, 3),
                        audioFormat = AudioFormat.M4A,
                        apiKey = "key",
                    ),
                )

            assertEquals("呃 測試 Flowmingo", result.rawTranscript)
            assertEquals("測試 Flowmingo。", result.polishedText)
            assertEquals(listOf("zh-TW", "en"), result.detectedLanguages)
            assertEquals("gemini-flash", result.providerId)
            assertTrue(result.latencyMs >= 0)
        }

    @Test
    fun `mapHttpStatus maps API_KEY_INVALID, quotaExceeded, transient 429, unsupported audio, and 5xx`() {
        val badKey400 =
            GeminiAudioProvider.mapHttpStatus(
                400,
                """{"error":{"code":400,"message":"API key not valid.","status":"INVALID_ARGUMENT",""" +
                    """"details":[{"reason":"API_KEY_INVALID"}]}}""",
            )
        assertEquals(TranscriptionErrorKind.AUTH_INVALID, badKey400.kind)
        assertEquals(400, badKey400.httpStatusCode)

        val unsupportedAudio =
            GeminiAudioProvider.mapHttpStatus(400, """{"error":{"message":"Unsupported MIME type audio/xyz"}}""")
        assertEquals(TranscriptionErrorKind.AUDIO_CORRUPTED, unsupportedAudio.kind)

        val auth401 = GeminiAudioProvider.mapHttpStatus(401, "Unauthorized")
        assertEquals(TranscriptionErrorKind.AUTH_INVALID, auth401.kind)

        val quota403 =
            GeminiAudioProvider.mapHttpStatus(403, """{"error":{"message":"Quota exceeded for billing project"}}""")
        assertEquals(TranscriptionErrorKind.QUOTA_EXCEEDED, quota403.kind)

        val quota429 =
            GeminiAudioProvider.mapHttpStatus(429, """{"error":{"message":"You exceeded your current quota"}}""")
        assertEquals(TranscriptionErrorKind.QUOTA_EXCEEDED, quota429.kind)

        val transient429 =
            GeminiAudioProvider.mapHttpStatus(429, """{"error":{"message":"Resource exhausted, retry later"}}""")
        assertEquals(TranscriptionErrorKind.RATE_LIMITED, transient429.kind)

        val server503 = GeminiAudioProvider.mapHttpStatus(503, "Service Unavailable")
        assertEquals(TranscriptionErrorKind.SERVER_ERROR, server503.kind)
    }

    @Test
    fun `malformed JSON and transport errors map to INVALID_RESPONSE, TIMEOUT, and NETWORK_OFFLINE`() =
        runTest {
            val badJsonProvider =
                GeminiAudioProvider(
                    httpClient = stubClient { HttpResponseData(200, "not-json".toByteArray()) },
                )
            val err =
                assertThrows(TranscriptionError::class.java) {
                    kotlinx.coroutines.runBlocking {
                        badJsonProvider.transcribe(
                            TranscriptionRequest(byteArrayOf(1), AudioFormat.WAV, apiKey = "k"),
                        )
                    }
                }
            assertEquals(TranscriptionErrorKind.INVALID_RESPONSE, err.kind)

            assertEquals(
                TranscriptionErrorKind.TIMEOUT,
                GeminiAudioProvider.mapTransportError(SocketTimeoutException("read timed out")).kind,
            )
            assertEquals(
                TranscriptionErrorKind.NETWORK_OFFLINE,
                GeminiAudioProvider.mapTransportError(UnknownHostException("generativelanguage.googleapis.com")).kind,
            )
        }
}
