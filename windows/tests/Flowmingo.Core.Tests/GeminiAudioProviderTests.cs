using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class GeminiAudioProviderTests
{
    [Fact]
    public void ModelPresets_HasExpectedDefaultAndPresetsList()
    {
        Assert.Equal("gemini-3.5-flash-lite", GeminiModelPresets.DefaultModel);
        Assert.Equal("gemini-3.5-flash-lite", GeminiAudioProvider.DefaultModel);
        Assert.Contains("gemini-3.5-flash-lite", GeminiModelPresets.All);
        Assert.Contains("gemini-3.6-flash", GeminiModelPresets.All);
        Assert.Contains("gemini-3.8-flash", GeminiModelPresets.All);
        Assert.Contains("gemini-4-hydrogen", GeminiModelPresets.All);
        Assert.Contains("gemini-2.5-flash-lite", GeminiModelPresets.All);
    }

    [Fact]
    public void BuildHttpRequest_SetsHeadersEndpointSchemaAndMinimalThinkingForDefaultModel()
    {
        var http = new FakeHttpClientAdapter();
        var provider = new GeminiAudioProvider(http);
        var request = new TranscriptionRequest(
            AudioData: new byte[] { 1, 2, 3, 4 },
            AudioFormat: AudioFormat.Wav,
            DictionaryEntries: [new DictionaryEntry { Term = "Flowmingo", Hints = ["佛羅明哥"] }],
            ApiKey: "secret-key-123");

        HttpRequestData httpRequest = provider.BuildHttpRequest(request);

        Assert.Equal(HttpMethod.Post, httpRequest.Method);
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent",
            httpRequest.Endpoint.ToString());
        Assert.Equal("secret-key-123", httpRequest.Headers["x-goog-api-key"]);
        Assert.Equal("application/json", httpRequest.Headers["Content-Type"]);

        JsonNode? root = JsonNode.Parse(Encoding.UTF8.GetString(httpRequest.Body.Span));
        Assert.NotNull(root);
        Assert.Equal("application/json", root["generationConfig"]?["responseMimeType"]?.GetValue<string>());
        Assert.Null(root["generationConfig"]?["temperature"]);
        Assert.Equal("minimal", root["generationConfig"]?["thinkingConfig"]?["thinkingLevel"]?.GetValue<string>());
        Assert.Null(root["generationConfig"]?["thinkingConfig"]?["thinkingBudget"]);
        Assert.NotNull(root["generationConfig"]?["responseSchema"]?["properties"]?["polished_text"]);
        Assert.Equal("audio/wav", root["contents"]?[0]?["parts"]?[0]?["inlineData"]?["mimeType"]?.GetValue<string>());
        Assert.Equal(
            Convert.ToBase64String([1, 2, 3, 4]),
            root["contents"]?[0]?["parts"]?[0]?["inlineData"]?["data"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("gemini-2.5-flash-lite", 0, null, 0.1)]
    [InlineData("gemini-3.5-flash-lite", null, "minimal", null)]
    [InlineData("gemini-3.6-flash", null, "minimal", null)]
    [InlineData("gemini-3.8-flash", null, "minimal", null)]
    [InlineData("gemini-4-hydrogen", null, "minimal", null)]
    public void BuildHttpRequest_ConfiguresThinkingAndLegacyTemperaturePerModel(
        string model,
        int? expectedBudget,
        string? expectedLevel,
        double? expectedTemperature)
    {
        var provider = new GeminiAudioProvider(new FakeHttpClientAdapter(), model: model);
        var request = new TranscriptionRequest(
            AudioData: new byte[] { 9, 8, 7 },
            AudioFormat: AudioFormat.M4a,
            DictionaryEntries: Array.Empty<DictionaryEntry>(),
            ApiKey: "key");

        HttpRequestData httpRequest = provider.BuildHttpRequest(request);
        JsonNode? root = JsonNode.Parse(Encoding.UTF8.GetString(httpRequest.Body.Span));
        Assert.NotNull(root);

        JsonNode? genConfig = root["generationConfig"];
        Assert.NotNull(genConfig);
        Assert.Equal(expectedTemperature, genConfig["temperature"]?.GetValue<double>());
        Assert.Equal(expectedBudget, genConfig["thinkingConfig"]?["thinkingBudget"]?.GetValue<int>());
        Assert.Equal(expectedLevel, genConfig["thinkingConfig"]?["thinkingLevel"]?.GetValue<string>());
    }

    [Fact]
    public void ParseResponse_IgnoresThoughtPartsAndExtractsStructuredJson()
    {
        var provider = new GeminiAudioProvider(new FakeHttpClientAdapter());
        const string responseJson = """
            {
              "candidates": [
                {
                  "content": {
                    "parts": [
                      { "thought": true, "text": "internal chain of thought..." },
                      {
                        "text": "{\"raw_transcript\":\"呃 測試一下\",\"polished_text\":\"測試一下。\",\"detected_languages\":[\"zh-TW\"]}"
                      }
                    ]
                  }
                }
              ]
            }
            """;

        TranscriptionResult result = provider.ParseResponse(Encoding.UTF8.GetBytes(responseJson), latencyMs: 240);

        Assert.Equal("呃 測試一下", result.RawTranscript);
        Assert.Equal("測試一下。", result.PolishedText);
        Assert.Equal(["zh-TW"], result.DetectedLanguages);
        Assert.Equal("gemini-flash", result.ProviderId);
        Assert.Equal(240, result.LatencyMs);
    }

    [Theory]
    [InlineData(400, "{\"error\":{\"message\":\"API_KEY_INVALID\"}}", TranscriptionErrorKind.AuthInvalid)]
    [InlineData(400, "{\"error\":{\"message\":\"Unsupported audio mime type\"}}", TranscriptionErrorKind.AudioCorrupted)]
    [InlineData(400, "{\"error\":{\"message\":\"Malformed request\"}}", TranscriptionErrorKind.InvalidResponse)]
    [InlineData(401, "Unauthorized", TranscriptionErrorKind.AuthInvalid)]
    [InlineData(403, "PERMISSION_DENIED", TranscriptionErrorKind.AuthInvalid)]
    [InlineData(403, "Quota exceeded for project", TranscriptionErrorKind.QuotaExceeded)]
    [InlineData(429, "Too many requests", TranscriptionErrorKind.RateLimited)]
    [InlineData(429, "You exceeded your current quota, check billing", TranscriptionErrorKind.QuotaExceeded)]
    [InlineData(500, "Internal Server Error", TranscriptionErrorKind.ServerError)]
    [InlineData(503, "Service Unavailable", TranscriptionErrorKind.ServerError)]
    public void MapHttpStatus_MapsToExpectedTranscriptionErrorKind(
        int statusCode,
        string body,
        TranscriptionErrorKind expectedKind)
    {
        TranscriptionException error = GeminiAudioProvider.MapHttpStatus(statusCode, body);
        Assert.Equal(expectedKind, error.Kind);
        Assert.Equal(statusCode, error.HttpStatusCode);
    }

    [Fact]
    public async Task TranscribeAsync_MapsTimeoutAndNetworkErrors()
    {
        var http = new FakeHttpClientAdapter
        {
            Handler = (_, _) => throw new TaskCanceledException("Request timed out", new TimeoutException()),
        };
        var provider = new GeminiAudioProvider(http, resiliencePolicy: GeminiResiliencePolicy.Disabled);
        var request = new TranscriptionRequest(new byte[] { 1, 2 }, AudioFormat.Wav, Array.Empty<DictionaryEntry>(), "key");

        TranscriptionException timeoutEx = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(request));
        Assert.Equal(TranscriptionErrorKind.Timeout, timeoutEx.Kind);

        http.Handler = (_, _) => throw new HttpRequestException("No such host", new SocketException((int)SocketError.HostNotFound));
        TranscriptionException offlineEx = await Assert.ThrowsAsync<TranscriptionException>(() => provider.TranscribeAsync(request));
        Assert.Equal(TranscriptionErrorKind.NetworkOffline, offlineEx.Kind);
    }

    [Fact]
    public async Task TranscribeAsync_RetriesTransient503ThenFallsBackToGemini25FlashLite()
    {
        var fastPolicy = new GeminiResiliencePolicy(
            SameModelRetryDelays: [TimeSpan.Zero],
            FallbackDelay: TimeSpan.Zero,
            TimeoutFallbackDelay: TimeSpan.Zero,
            FallbackModels: null);
        const string okJson = """
            {
              "candidates": [
                {
                  "content": {
                    "parts": [
                      {
                        "text": "{\"raw_transcript\":\"備援成功\",\"polished_text\":\"備援成功。\",\"detected_languages\":[\"zh-TW\"]}"
                      }
                    ]
                  }
                }
              ]
            }
            """;
        List<string> endpoints = [];
        int calls = 0;
        var http = new FakeHttpClientAdapter
        {
            Handler = (req, _) =>
            {
                endpoints.Add(req.Endpoint.ToString());
                calls += 1;
                return Task.FromResult(
                    calls <= 2
                        ? new HttpResponseData(503, Encoding.UTF8.GetBytes("{\"error\":{\"status\":\"UNAVAILABLE\"}}"))
                        : new HttpResponseData(200, Encoding.UTF8.GetBytes(okJson)));
            },
        };

        var provider = new GeminiAudioProvider(http, model: "gemini-3.5-flash-lite", resiliencePolicy: fastPolicy);
        TranscriptionResult result = await provider.TranscribeAsync(
            new TranscriptionRequest(new byte[] { 1, 2 }, AudioFormat.M4a, Array.Empty<DictionaryEntry>(), "key"));

        Assert.Equal("備援成功。", result.PolishedText);
        Assert.Equal(3, endpoints.Count);
        Assert.Contains("gemini-3.5-flash-lite:generateContent", endpoints[0], StringComparison.Ordinal);
        Assert.Contains("gemini-3.5-flash-lite:generateContent", endpoints[1], StringComparison.Ordinal);
        Assert.Contains("gemini-2.5-flash-lite:generateContent", endpoints[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranscribeAsync_DowngradesMinimalToLowWhenModelRejectsMinimalWith400()
    {
        const string okJson = """
            {
              "candidates": [
                {
                  "content": {
                    "parts": [
                      {
                        "text": "{\"raw_transcript\":\"改用 low\",\"polished_text\":\"改用 low。\",\"detected_languages\":[\"zh-TW\"]}"
                      }
                    ]
                  }
                }
              ]
            }
            """;
        List<string?> levels = [];
        int attempt = 0;
        var http = new FakeHttpClientAdapter
        {
            Handler = (req, _) =>
            {
                JsonNode? body = JsonNode.Parse(Encoding.UTF8.GetString(req.Body.Span));
                levels.Add(body?["generationConfig"]?["thinkingConfig"]?["thinkingLevel"]?.GetValue<string>());
                attempt += 1;
                return Task.FromResult(
                    attempt == 1
                        ? new HttpResponseData(
                            400,
                            Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Thinking level MINIMAL is not supported for this model.\"}}"))
                        : new HttpResponseData(200, Encoding.UTF8.GetBytes(okJson)));
            },
        };

        var provider = new GeminiAudioProvider(http, model: "gemini-3.8-flash", resiliencePolicy: GeminiResiliencePolicy.Disabled);
        TranscriptionResult result = await provider.TranscribeAsync(
            new TranscriptionRequest(new byte[] { 1, 2 }, AudioFormat.M4a, Array.Empty<DictionaryEntry>(), "key"));

        Assert.Equal("改用 low。", result.PolishedText);
        Assert.Equal(["minimal", "low"], levels);
    }

    [Fact]
    public async Task TranscribeAsync_TimeoutImmediatelyFallsBackWithoutRetryingPrimary()
    {
        var fastPolicy = new GeminiResiliencePolicy(
            SameModelRetryDelays: [TimeSpan.Zero],
            FallbackDelay: TimeSpan.Zero,
            TimeoutFallbackDelay: TimeSpan.Zero,
            FallbackModels: null);
        const string okJson = """
            {
              "candidates": [
                {
                  "content": {
                    "parts": [
                      {
                        "text": "{\"raw_transcript\":\"逾時備援\",\"polished_text\":\"逾時備援。\",\"detected_languages\":[\"zh-TW\"]}"
                      }
                    ]
                  }
                }
              ]
            }
            """;
        List<string> endpoints = [];
        int calls = 0;
        var http = new FakeHttpClientAdapter
        {
            Handler = (req, _) =>
            {
                endpoints.Add(req.Endpoint.ToString());
                calls += 1;
                if (calls == 1)
                {
                    throw new TimeoutException("timed out");
                }

                return Task.FromResult(new HttpResponseData(200, Encoding.UTF8.GetBytes(okJson)));
            },
        };

        var provider = new GeminiAudioProvider(http, model: "gemini-3.6-flash", resiliencePolicy: fastPolicy);
        TranscriptionResult result = await provider.TranscribeAsync(
            new TranscriptionRequest(new byte[] { 1, 2 }, AudioFormat.M4a, Array.Empty<DictionaryEntry>(), "key"));

        Assert.Equal("逾時備援。", result.PolishedText);
        Assert.Equal(2, endpoints.Count);
        Assert.Contains("gemini-3.6-flash:generateContent", endpoints[0], StringComparison.Ordinal);
        Assert.Contains("gemini-2.5-flash-lite:generateContent", endpoints[1], StringComparison.Ordinal);
    }
}
