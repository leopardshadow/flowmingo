using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Flowmingo.Core.Models;
using Flowmingo.Core.Prompt;

namespace Flowmingo.Core.Provider;

public interface ITranscriptionProvider
{
    string ProviderId { get; }

    Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record HttpRequestData(
    Uri Endpoint,
    HttpMethod Method,
    IReadOnlyDictionary<string, string> Headers,
    ReadOnlyMemory<byte> Body,
    TimeSpan Timeout);

public sealed record HttpResponseData(
    int StatusCode,
    ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    public string? GetHeader(string name)
    {
        if (Headers is null || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (Headers.TryGetValue(name, out string? direct))
        {
            return direct;
        }

        foreach (KeyValuePair<string, string> pair in Headers)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    public string? ETag => GetHeader("ETag");
}

public interface IHttpClientAdapter
{
    Task<HttpResponseData> SendAsync(
        HttpRequestData request,
        CancellationToken cancellationToken = default);
}

public sealed class SystemHttpClientAdapter : IHttpClientAdapter, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public SystemHttpClientAdapter(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
    }

    public async Task<HttpResponseData> SendAsync(
        HttpRequestData request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var message = new HttpRequestMessage(request.Method, request.Endpoint);
        string? contentType = null;
        foreach (KeyValuePair<string, string> header in request.Headers)
        {
            if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = header.Value;
            }
            else
            {
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (!request.Body.IsEmpty)
        {
            var content = new ByteArrayContent(request.Body.ToArray());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
            message.Content = content;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Timeout > TimeSpan.Zero && request.Timeout != System.Threading.Timeout.InfiniteTimeSpan)
        {
            timeoutCts.CancelAfter(request.Timeout);
        }

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(message, timeoutCts.Token);
            byte[] responseBytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token);

            Dictionary<string, string> responseHeaders = new(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
            {
                responseHeaders[header.Key] = string.Join(", ", header.Value);
            }

            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Content.Headers)
            {
                responseHeaders[header.Key] = string.Join(", ", header.Value);
            }

            if (response.Headers.ETag is not null && !responseHeaders.ContainsKey("ETag"))
            {
                responseHeaders["ETag"] = response.Headers.ETag.ToString();
            }

            return new HttpResponseData((int)response.StatusCode, responseBytes, responseHeaders);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"HTTP request timed out after {request.Timeout.TotalSeconds:F1}s.", ex);
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}

public static class GeminiModelPresets
{
    public const string DefaultModel = "gemini-3.5-flash-lite";

    public static IReadOnlyList<string> All { get; } =
    [
        "gemini-3.5-flash-lite",
        "gemini-3.6-flash",
        "gemini-3.8-flash",
        "gemini-4-hydrogen",
        "gemini-2.5-flash-lite",
    ];
}

public sealed record GeminiResiliencePolicy(
    IReadOnlyList<TimeSpan> SameModelRetryDelays,
    TimeSpan FallbackDelay,
    TimeSpan TimeoutFallbackDelay,
    IReadOnlyList<string>? FallbackModels = null)
{
    public static GeminiResiliencePolicy Default { get; } = new(
        SameModelRetryDelays: [TimeSpan.FromMilliseconds(400)],
        FallbackDelay: TimeSpan.FromMilliseconds(800),
        TimeoutFallbackDelay: TimeSpan.FromMilliseconds(200),
        FallbackModels: null);

    public static GeminiResiliencePolicy Disabled { get; } = new(
        SameModelRetryDelays: Array.Empty<TimeSpan>(),
        FallbackDelay: TimeSpan.Zero,
        TimeoutFallbackDelay: TimeSpan.Zero,
        FallbackModels: Array.Empty<string>());

    public IReadOnlyList<string> ResolveFallbackModels(string primaryModel)
    {
        string normalizedPrimary = (primaryModel ?? string.Empty).Trim();
        IReadOnlyList<string> candidates = FallbackModels ?? DefaultFallbackModels(normalizedPrimary);
        List<string> result = [];
        foreach (string candidate in candidates)
        {
            string trimmed = (candidate ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed)
                && !trimmed.Equals(normalizedPrimary, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    public static IReadOnlyList<string> DefaultFallbackModels(string primaryModel) =>
        (primaryModel ?? string.Empty).Trim().Equals("gemini-2.5-flash-lite", StringComparison.OrdinalIgnoreCase)
            ? ["gemini-3.5-flash-lite"]
            : ["gemini-2.5-flash-lite"];
}

/// <summary>
/// Single-pass multimodal Gemini Flash transcription and writing-polish provider.
/// </summary>
public sealed class GeminiAudioProvider : ITranscriptionProvider
{
    public const string DefaultModel = GeminiModelPresets.DefaultModel;
    public const string DefaultBaseEndpoint = "https://generativelanguage.googleapis.com";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly IHttpClientAdapter _httpClient;

    public GeminiAudioProvider(
        IHttpClientAdapter httpClient,
        string model = DefaultModel,
        string baseEndpoint = DefaultBaseEndpoint,
        TimeSpan? timeout = null,
        bool disableThinking = true,
        GeminiResiliencePolicy? resiliencePolicy = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        BaseEndpoint = string.IsNullOrWhiteSpace(baseEndpoint) ? DefaultBaseEndpoint : baseEndpoint.Trim();
        Timeout = timeout ?? DefaultTimeout;
        DisableThinking = disableThinking;
        ResiliencePolicy = resiliencePolicy ?? GeminiResiliencePolicy.Default;
    }

    public string ProviderId => "gemini-flash";
    public string Model { get; }
    public string BaseEndpoint { get; }
    public TimeSpan Timeout { get; }
    public bool DisableThinking { get; }
    public GeminiResiliencePolicy ResiliencePolicy { get; }

    public HttpRequestData BuildHttpRequest(TranscriptionRequest request) =>
        BuildHttpRequest(request, Model, forceLowThinking: false);

    private HttpRequestData BuildHttpRequest(
        TranscriptionRequest request,
        string targetModel,
        bool forceLowThinking)
    {
        ArgumentNullException.ThrowIfNull(request);

        string trimmedBase = BaseEndpoint.TrimEnd('/');
        string endpointString = $"{trimmedBase}/v1beta/models/{targetModel}:generateContent";
        if (!Uri.TryCreate(endpointString, UriKind.Absolute, out Uri? endpointUri))
        {
            throw new TranscriptionException(
                TranscriptionErrorKind.Unknown,
                $"Invalid Gemini endpoint URL: {endpointString}");
        }

        string systemPrompt = PromptBuilder.BuildSystemPrompt(request.DictionaryEntries);
        JsonObject responseSchema = PromptBuilder.BuildResponseSchema();
        string base64Audio = Convert.ToBase64String(request.AudioData.Span);
        GeminiThinkingConfig? thinkingConfig = BuildThinkingConfig(targetModel, forceLowThinking);
        double? temperature = UsesLegacySamplingParameters(targetModel) ? 0.1 : null;

        var payload = new GeminiGenerateContentRequest
        {
            SystemInstruction = new GeminiContent
            {
                Parts = [new GeminiPart { Text = systemPrompt }],
            },
            Contents =
            [
                new GeminiContent
                {
                    Role = "user",
                    Parts =
                    [
                        new GeminiPart
                        {
                            InlineData = new GeminiInlineData
                            {
                                MimeType = request.AudioFormat.GetMimeType(),
                                Data = base64Audio,
                            },
                        },
                        new GeminiPart
                        {
                            Text = "請依系統規則將此音檔轉錄為原始逐字稿與書面整理結果。",
                        },
                    ],
                },
            ],
            GenerationConfig = new GeminiGenerationConfig
            {
                ResponseMimeType = "application/json",
                Temperature = temperature,
                ResponseSchema = responseSchema,
                ThinkingConfig = thinkingConfig,
            },
        };

        byte[] encodedBody = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json",
            ["x-goog-api-key"] = request.ApiKey,
        };

        return new HttpRequestData(
            Endpoint: endpointUri,
            Method: HttpMethod.Post,
            Headers: headers,
            Body: encodedBody,
            Timeout: Timeout);
    }

    public TranscriptionResult ParseResponse(ReadOnlySpan<byte> body, int latencyMs)
    {
        JsonDocument envelopeDoc;
        try
        {
            envelopeDoc = JsonDocument.Parse(body.ToArray());
        }
        catch (JsonException ex)
        {
            throw new TranscriptionException(
                TranscriptionErrorKind.InvalidResponse,
                $"Failed to decode Gemini response envelope: {ex.Message}",
                innerException: ex);
        }

        string? text = null;
        using (envelopeDoc)
        {
            if (envelopeDoc.RootElement.ValueKind == JsonValueKind.Object
                && envelopeDoc.RootElement.TryGetProperty("candidates", out JsonElement candidates)
                && candidates.ValueKind == JsonValueKind.Array
                && candidates.GetArrayLength() > 0)
            {
                JsonElement firstCandidate = candidates[0];
                if (firstCandidate.ValueKind == JsonValueKind.Object
                    && firstCandidate.TryGetProperty("content", out JsonElement content)
                    && content.ValueKind == JsonValueKind.Object
                    && content.TryGetProperty("parts", out JsonElement parts)
                    && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement part in parts.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (part.TryGetProperty("thought", out JsonElement thoughtEl)
                            && thoughtEl.ValueKind == JsonValueKind.True)
                        {
                            continue;
                        }

                        if (part.TryGetProperty("text", out JsonElement textEl)
                            && textEl.ValueKind == JsonValueKind.String)
                        {
                            text = textEl.GetString();
                            break;
                        }
                    }
                }
            }
        }

        if (text is null)
        {
            throw new TranscriptionException(
                TranscriptionErrorKind.InvalidResponse,
                "Gemini response contained no JSON text payload");
        }

        JsonDocument outputDoc;
        try
        {
            outputDoc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new TranscriptionException(
                TranscriptionErrorKind.InvalidResponse,
                $"Failed to decode structured dictation JSON: {ex.Message}",
                innerException: ex);
        }

        using (outputDoc)
        {
            JsonElement root = outputDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("raw_transcript", out JsonElement rawEl)
                || rawEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("polished_text", out JsonElement polishedEl)
                || polishedEl.ValueKind != JsonValueKind.String)
            {
                throw new TranscriptionException(
                    TranscriptionErrorKind.InvalidResponse,
                    "Structured dictation JSON was missing required fields");
            }

            List<string> detectedLanguages = [];
            if (root.TryGetProperty("detected_languages", out JsonElement langsEl)
                && langsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement langEl in langsEl.EnumerateArray())
                {
                    if (langEl.ValueKind == JsonValueKind.String)
                    {
                        string? lang = langEl.GetString();
                        if (!string.IsNullOrEmpty(lang))
                        {
                            detectedLanguages.Add(lang);
                        }
                    }
                }
            }

            return new TranscriptionResult(
                RawTranscript: rawEl.GetString() ?? string.Empty,
                PolishedText: polishedEl.GetString() ?? string.Empty,
                DetectedLanguages: detectedLanguages,
                ProviderId: ProviderId,
                LatencyMs: Math.Max(0, latencyMs));
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        TranscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        TranscriptionException lastError;
        try
        {
            return await SendAttemptAsync(request, Model, cancellationToken).ConfigureAwait(false);
        }
        catch (TranscriptionException ex)
        {
            lastError = ex;
        }

        if (!IsInFlightRetryable(lastError))
        {
            throw lastError;
        }

        if (lastError.Kind != TranscriptionErrorKind.Timeout)
        {
            foreach (TimeSpan delay in ResiliencePolicy.SameModelRetryDelays)
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    return await SendAttemptAsync(request, Model, cancellationToken).ConfigureAwait(false);
                }
                catch (TranscriptionException ex)
                {
                    lastError = ex;
                    if (!IsInFlightRetryable(lastError))
                    {
                        throw lastError;
                    }

                    if (lastError.Kind == TranscriptionErrorKind.Timeout)
                    {
                        break;
                    }
                }
            }
        }

        foreach (string fallbackModel in ResiliencePolicy.ResolveFallbackModels(Model))
        {
            TimeSpan delay = lastError.Kind == TranscriptionErrorKind.Timeout
                ? ResiliencePolicy.TimeoutFallbackDelay
                : ResiliencePolicy.FallbackDelay;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await SendAttemptAsync(request, fallbackModel, cancellationToken).ConfigureAwait(false);
            }
            catch (TranscriptionException ex)
            {
                lastError = ex;
                if (!IsInFlightRetryable(lastError))
                {
                    throw lastError;
                }
            }
        }

        throw lastError;
    }

    private async Task<TranscriptionResult> SendAttemptAsync(
        TranscriptionRequest request,
        string targetModel,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SendSingleRequestAsync(
                request,
                targetModel,
                forceLowThinking: false,
                cancellationToken).ConfigureAwait(false);
        }
        catch (TranscriptionException ex) when (ex.HttpStatusCode == 400
            && IsUnsupportedMinimalThinkingBody(ex.Message))
        {
            return await SendSingleRequestAsync(
                request,
                targetModel,
                forceLowThinking: true,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TranscriptionResult> SendSingleRequestAsync(
        TranscriptionRequest request,
        string targetModel,
        bool forceLowThinking,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        HttpRequestData httpRequest = BuildHttpRequest(request, targetModel, forceLowThinking);

        HttpResponseData response;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw MapTransportError(ex);
        }

        int latencyMs = (int)Math.Max(0, stopwatch.ElapsedMilliseconds);
        if (response.StatusCode is < 200 or > 299)
        {
            string? bodyText = response.Body.IsEmpty
                ? null
                : Encoding.UTF8.GetString(response.Body.Span);
            throw MapHttpStatus(response.StatusCode, bodyText);
        }

        return ParseResponse(response.Body.Span, latencyMs);
    }

    public static TranscriptionException MapHttpStatus(int statusCode, string? responseBody = null)
    {
        string snippet = string.IsNullOrEmpty(responseBody)
            ? $"HTTP {statusCode}"
            : responseBody.Length <= 240
                ? responseBody
                : responseBody[..240];

        return statusCode switch
        {
            400 when IsAuthInvalidBody(responseBody) =>
                new TranscriptionException(TranscriptionErrorKind.AuthInvalid, snippet, statusCode),
            400 when IsUnsupportedAudioBody(responseBody) =>
                new TranscriptionException(TranscriptionErrorKind.AudioCorrupted, snippet, statusCode),
            400 =>
                new TranscriptionException(TranscriptionErrorKind.InvalidResponse, snippet, statusCode),
            401 =>
                new TranscriptionException(TranscriptionErrorKind.AuthInvalid, snippet, statusCode),
            403 when IsQuotaExhaustedBody(responseBody) =>
                new TranscriptionException(TranscriptionErrorKind.QuotaExceeded, snippet, statusCode),
            403 =>
                new TranscriptionException(TranscriptionErrorKind.AuthInvalid, snippet, statusCode),
            429 when IsQuotaExhaustedBody(responseBody) =>
                new TranscriptionException(TranscriptionErrorKind.QuotaExceeded, snippet, statusCode),
            429 =>
                new TranscriptionException(TranscriptionErrorKind.RateLimited, snippet, statusCode),
            >= 500 and <= 599 =>
                new TranscriptionException(TranscriptionErrorKind.ServerError, snippet, statusCode),
            _ =>
                new TranscriptionException(TranscriptionErrorKind.Unknown, snippet, statusCode),
        };
    }

    public static TranscriptionException MapTransportError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is TranscriptionException transcriptionException)
        {
            return transcriptionException;
        }

        if (exception is TimeoutException)
        {
            return new TranscriptionException(TranscriptionErrorKind.Timeout, exception.Message, innerException: exception);
        }

        if (exception is TaskCanceledException or OperationCanceledException)
        {
            return new TranscriptionException(TranscriptionErrorKind.Timeout, exception.Message, innerException: exception);
        }

        if (exception is SocketException)
        {
            return new TranscriptionException(TranscriptionErrorKind.NetworkOffline, exception.Message, innerException: exception);
        }

        if (exception is HttpRequestException httpEx)
        {
            if (httpEx.InnerException is TimeoutException
                || httpEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || httpEx.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return new TranscriptionException(TranscriptionErrorKind.Timeout, httpEx.Message, innerException: httpEx);
            }

            return new TranscriptionException(TranscriptionErrorKind.NetworkOffline, httpEx.Message, innerException: httpEx);
        }

        if (exception is IOException ioEx)
        {
            if (ioEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || ioEx.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return new TranscriptionException(TranscriptionErrorKind.Timeout, ioEx.Message, innerException: ioEx);
            }

            return new TranscriptionException(TranscriptionErrorKind.NetworkOffline, ioEx.Message, innerException: ioEx);
        }

        return new TranscriptionException(TranscriptionErrorKind.Unknown, exception.Message, innerException: exception);
    }

    private GeminiThinkingConfig? BuildThinkingConfig(string targetModel, bool forceLowThinking)
    {
        if (!DisableThinking)
        {
            return null;
        }

        if (targetModel.Contains("2.5", StringComparison.OrdinalIgnoreCase)
            || targetModel.Contains("thinking", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiThinkingConfig { ThinkingBudget = 0 };
        }

        if (targetModel.Contains("gemini-3", StringComparison.OrdinalIgnoreCase)
            || targetModel.Contains("gemini-4", StringComparison.OrdinalIgnoreCase))
        {
            return new GeminiThinkingConfig
            {
                ThinkingLevel = forceLowThinking ? "low" : "minimal",
            };
        }

        return null;
    }

    private static bool UsesLegacySamplingParameters(string targetModel) =>
        targetModel.Contains("gemini-2", StringComparison.OrdinalIgnoreCase)
        || targetModel.Contains("gemini-1", StringComparison.OrdinalIgnoreCase);

    private static bool IsInFlightRetryable(TranscriptionException error) =>
        error.Kind is TranscriptionErrorKind.ServerError
            or TranscriptionErrorKind.RateLimited
            or TranscriptionErrorKind.Timeout;

    private static bool IsUnsupportedMinimalThinkingBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return false;
        }

        bool mentionsThinking = body.Contains("thinking", StringComparison.OrdinalIgnoreCase);
        bool mentionsRejection = body.Contains("minimal", StringComparison.OrdinalIgnoreCase)
            || body.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || body.Contains("unsupported", StringComparison.OrdinalIgnoreCase);
        return mentionsThinking && mentionsRejection;
    }

    private static bool IsAuthInvalidBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return false;
        }

        if (body.Contains("api_key_invalid", StringComparison.OrdinalIgnoreCase)
            || body.Contains("api key not valid", StringComparison.OrdinalIgnoreCase)
            || body.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase)
            || body.Contains("permission_denied", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return body.Contains("invalid_argument", StringComparison.OrdinalIgnoreCase)
            && body.Contains("api key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsQuotaExhaustedBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return false;
        }

        return body.Contains("exceeded your current quota", StringComparison.OrdinalIgnoreCase)
            || body.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase)
            || body.Contains("quotaexceeded", StringComparison.OrdinalIgnoreCase)
            || body.Contains("billing", StringComparison.OrdinalIgnoreCase)
            || body.Contains("daily limit", StringComparison.OrdinalIgnoreCase)
            || (body.Contains("quota", StringComparison.OrdinalIgnoreCase)
                && body.Contains("project", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsUnsupportedAudioBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return false;
        }

        return body.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            && (body.Contains("mime", StringComparison.OrdinalIgnoreCase)
                || body.Contains("audio", StringComparison.OrdinalIgnoreCase)
                || body.Contains("format", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class GeminiGenerateContentRequest
    {
        [JsonPropertyName("systemInstruction")]
        public required GeminiContent SystemInstruction { get; init; }

        [JsonPropertyName("contents")]
        public required IReadOnlyList<GeminiContent> Contents { get; init; }

        [JsonPropertyName("generationConfig")]
        public required GeminiGenerationConfig GenerationConfig { get; init; }
    }

    private sealed class GeminiContent
    {
        [JsonPropertyName("role")]
        public string? Role { get; init; }

        [JsonPropertyName("parts")]
        public required IReadOnlyList<GeminiPart> Parts { get; init; }
    }

    private sealed class GeminiPart
    {
        [JsonPropertyName("text")]
        public string? Text { get; init; }

        [JsonPropertyName("inlineData")]
        public GeminiInlineData? InlineData { get; init; }
    }

    private sealed class GeminiInlineData
    {
        [JsonPropertyName("mimeType")]
        public required string MimeType { get; init; }

        [JsonPropertyName("data")]
        public required string Data { get; init; }
    }

    private sealed class GeminiThinkingConfig
    {
        [JsonPropertyName("thinkingBudget")]
        public int? ThinkingBudget { get; init; }

        [JsonPropertyName("thinkingLevel")]
        public string? ThinkingLevel { get; init; }
    }

    private sealed class GeminiGenerationConfig
    {
        [JsonPropertyName("responseMimeType")]
        public required string ResponseMimeType { get; init; }

        [JsonPropertyName("temperature")]
        public double? Temperature { get; init; }

        [JsonPropertyName("responseSchema")]
        public required JsonObject ResponseSchema { get; init; }

        [JsonPropertyName("thinkingConfig")]
        public GeminiThinkingConfig? ThinkingConfig { get; init; }
    }
}
