using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Storage;

namespace Flowmingo.Core.Sync;

/// <summary>
/// Synchronizes the local personal dictionary SQLite vault with a Private (Secret) GitHub Gist.
/// Supports auto-discovery, Secret Gist creation, ETag 304 conditional checks, single batch PATCH,
/// deterministic LWW merge with tombstones, and single-flight concurrency protection.
/// </summary>
public sealed class GitHubGistDictionarySyncEngine : IDictionarySyncEngine
{
    public const string DefaultBaseEndpoint = "https://api.github.com";
    public const string DefaultFileName = "flowmingo-dictionary.json";
    public const string DefaultGistDescription = "Flowmingo Personal Dictionary (Cross-Platform Sync)";
    public const string GitHubApiVersion = "2022-11-28";
    public const string UserAgentValue = "Flowmingo";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions DictionaryJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new SyncStatusJsonConverter(),
            new UtcDateTimeOffsetJsonConverter(),
        },
    };

    private readonly IRecordingVault _vault;
    private readonly IHttpClientAdapter _httpClient;
    private readonly IGistTokenProvider _tokenProvider;
    private readonly IClock _clock;
    private readonly object _flightLock = new();
    private Task<DictionarySyncResult>? _inFlightSync;

    public GitHubGistDictionarySyncEngine(
        IRecordingVault vault,
        IHttpClientAdapter httpClient,
        IGistTokenProvider tokenProvider,
        IClock? clock = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _clock = clock ?? new SystemClock();
    }

    public Task<DictionarySyncResult> SyncAsync(
        GistSyncConfiguration configuration,
        bool forceFullSync = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        Task<DictionarySyncResult> flightTask;
        TaskCompletionSource<DictionarySyncResult>? leaderTcs = null;

        lock (_flightLock)
        {
            if (_inFlightSync is not null && !_inFlightSync.IsCompleted)
            {
                flightTask = _inFlightSync;
            }
            else
            {
                leaderTcs = new TaskCompletionSource<DictionarySyncResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlightSync = leaderTcs.Task;
                flightTask = leaderTcs.Task;
            }
        }

        if (leaderTcs is not null)
        {
            _ = ExecuteLeaderAsync(leaderTcs, configuration, forceFullSync);
        }

        return flightTask.WaitAsync(cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Single-flight leader captures all exceptions and propagates them to all awaiting callers via TaskCompletionSource.")]
    private async Task ExecuteLeaderAsync(
        TaskCompletionSource<DictionarySyncResult> leaderTcs,
        GistSyncConfiguration configuration,
        bool forceFullSync)
    {
        try
        {
            DictionarySyncResult result = await ExecuteSyncCoreAsync(
                configuration,
                forceFullSync,
                CancellationToken.None);
            lock (_flightLock)
            {
                if (ReferenceEquals(_inFlightSync, leaderTcs.Task))
                {
                    _inFlightSync = null;
                }
            }

            _ = leaderTcs.TrySetResult(result);
        }
        catch (Exception ex)
        {
            lock (_flightLock)
            {
                if (ReferenceEquals(_inFlightSync, leaderTcs.Task))
                {
                    _inFlightSync = null;
                }
            }

            _ = leaderTcs.TrySetException(ex);
        }
    }

    private async Task<DictionarySyncResult> ExecuteSyncCoreAsync(
        GistSyncConfiguration configuration,
        bool forceFullSync,
        CancellationToken cancellationToken)
    {
        string? rawToken = await _tokenProvider.GetGistTokenAsync(cancellationToken);
        string token = (rawToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(token))
        {
            throw new DictionarySyncException(
                DictionarySyncErrorKind.MissingToken,
                DictionarySyncErrorKind.MissingToken.GetUserFacingSummary());
        }

        string baseEndpoint = string.IsNullOrWhiteSpace(configuration.BaseEndpoint)
            ? DefaultBaseEndpoint
            : configuration.BaseEndpoint.Trim().TrimEnd('/');
        string fileName = string.IsNullOrWhiteSpace(configuration.FileName)
            ? DefaultFileName
            : configuration.FileName.Trim();
        string description = string.IsNullOrWhiteSpace(configuration.GistDescription)
            ? DefaultGistDescription
            : configuration.GistDescription.Trim();
        TimeSpan timeout = configuration.Timeout ?? DefaultTimeout;

        IReadOnlyList<DictionaryEntry> localEntries =
            await _vault.GetAllDictionaryEntriesIncludingDeletedAsync(cancellationToken);
        bool hasPendingLocal = await _vault.HasPendingDictionarySyncAsync(cancellationToken)
            || localEntries.Any(e => e.SyncStatus != SyncStatus.Synced);

        string? gistId = string.IsNullOrWhiteSpace(configuration.GistId)
            ? null
            : configuration.GistId.Trim();
        string? lastETag = string.IsNullOrWhiteSpace(configuration.LastETag)
            ? null
            : configuration.LastETag.Trim();
        bool discoveredExisting = false;

        // Step 1: Auto-discover existing Gist or auto-create Secret Gist if unbound.
        if (gistId is null)
        {
            gistId = await DiscoverExistingGistIdAsync(baseEndpoint, fileName, token, timeout, cancellationToken);
            if (gistId is not null)
            {
                discoveredExisting = true;
                lastETag = null;
            }
            else
            {
                DictionaryMergeResult initialMerge = DictionarySyncMerger.Merge(
                    localEntries,
                    Array.Empty<DictionaryEntry>());
                string initialContent = SerializeDictionaryEntries(initialMerge.MergedEntries);
                (string createdId, string? createdETag) = await CreateSecretGistAsync(
                    baseEndpoint,
                    fileName,
                    description,
                    initialContent,
                    token,
                    timeout,
                    cancellationToken);

                await PersistMergedEntriesAsync(localEntries, initialMerge.MergedEntries, cancellationToken);

                return new DictionarySyncResult(
                    GistId: createdId,
                    ETag: createdETag,
                    SyncedAtUtc: _clock.UtcNow,
                    NotModified: false,
                    PushedToRemote: true,
                    CreatedNewGist: true,
                    DiscoveredExistingGist: false,
                    ActiveEntryCount: initialMerge.ActiveEntryCount,
                    TombstoneCount: initialMerge.TombstoneCount,
                    LocalChangesApplied: initialMerge.LocalChangesApplied);
            }
        }

        // Step 2: Pull remote Gist (use conditional If-None-Match when local has no pending changes).
        string? conditionalETag = !forceFullSync && !hasPendingLocal ? lastETag : null;
        HttpResponseData getResponse = await SendGitHubRequestAsync(
            BuildUri($"{baseEndpoint}/gists/{Uri.EscapeDataString(gistId)}"),
            HttpMethod.Get,
            token,
            timeout,
            body: ReadOnlyMemory<byte>.Empty,
            ifNoneMatch: conditionalETag,
            cancellationToken: cancellationToken);

        if (getResponse.StatusCode == 304)
        {
            int activeCount = localEntries.Count(e => !e.DeletedAt.HasValue);
            int tombstoneCount = localEntries.Count - activeCount;
            return new DictionarySyncResult(
                GistId: gistId,
                ETag: getResponse.ETag ?? lastETag,
                SyncedAtUtc: _clock.UtcNow,
                NotModified: true,
                PushedToRemote: false,
                CreatedNewGist: false,
                DiscoveredExistingGist: discoveredExisting,
                ActiveEntryCount: activeCount,
                TombstoneCount: tombstoneCount,
                LocalChangesApplied: 0);
        }

        EnsureSuccessStatus(getResponse);

        string? currentETag = getResponse.ETag ?? lastETag;
        IReadOnlyList<DictionaryEntry> remoteEntries = await ExtractDictionaryEntriesFromGistAsync(
            getResponse.Body,
            fileName,
            token,
            timeout,
            cancellationToken);

        // Step 3: Deterministic LWW Merge.
        DictionaryMergeResult mergeResult = DictionarySyncMerger.Merge(localEntries, remoteEntries);
        bool pushedToRemote = false;

        // Step 4: Single batch PATCH only if merged state semantically differs from remote.
        if (mergeResult.ShouldPushToRemote)
        {
            string updatedJson = SerializeDictionaryEntries(mergeResult.MergedEntries);
            currentETag = await PatchGistContentAsync(
                baseEndpoint,
                gistId,
                fileName,
                updatedJson,
                token,
                timeout,
                cancellationToken) ?? currentETag;
            pushedToRemote = true;
        }

        // Step 5: Persist converged state to SQLite only after remote sync has succeeded.
        await PersistMergedEntriesAsync(localEntries, mergeResult.MergedEntries, cancellationToken);

        return new DictionarySyncResult(
            GistId: gistId,
            ETag: currentETag,
            SyncedAtUtc: _clock.UtcNow,
            NotModified: false,
            PushedToRemote: pushedToRemote,
            CreatedNewGist: false,
            DiscoveredExistingGist: discoveredExisting,
            ActiveEntryCount: mergeResult.ActiveEntryCount,
            TombstoneCount: mergeResult.TombstoneCount,
            LocalChangesApplied: mergeResult.LocalChangesApplied);
    }

    private async Task<string?> DiscoverExistingGistIdAsync(
        string baseEndpoint,
        string fileName,
        string token,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        HttpResponseData response = await SendGitHubRequestAsync(
            BuildUri($"{baseEndpoint}/gists?per_page=100"),
            HttpMethod.Get,
            token,
            timeout,
            body: ReadOnlyMemory<byte>.Empty,
            ifNoneMatch: null,
            cancellationToken: cancellationToken);

        EnsureSuccessStatus(response);

        JsonDocument doc = ParseJsonDocument(response.Body, "Gist list response");
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new DictionarySyncException(
                    DictionarySyncErrorKind.InvalidResponse,
                    "GitHub Gists list response was not a JSON array.");
            }

            List<(string Id, bool IsSecret, DateTimeOffset UpdatedAt)> candidates = [];
            foreach (JsonElement gist in doc.RootElement.EnumerateArray())
            {
                if (gist.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!gist.TryGetProperty("files", out JsonElement filesEl)
                    || filesEl.ValueKind != JsonValueKind.Object
                    || !HasMatchingFile(filesEl, fileName))
                {
                    continue;
                }

                string? id = gist.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                bool isPublic = gist.TryGetProperty("public", out JsonElement pubEl)
                    && pubEl.ValueKind == JsonValueKind.True;
                DateTimeOffset updatedAt = DateTimeOffset.MinValue;
                if (gist.TryGetProperty("updated_at", out JsonElement updatedEl)
                    && updatedEl.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(
                        updatedEl.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTimeOffset parsed))
                {
                    updatedAt = parsed.ToUniversalTime();
                }

                candidates.Add((id.Trim(), !isPublic, updatedAt));
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            return candidates
                .OrderByDescending(c => c.IsSecret)
                .ThenByDescending(c => c.UpdatedAt)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .First()
                .Id;
        }
    }

    private async Task<(string GistId, string? ETag)> CreateSecretGistAsync(
        string baseEndpoint,
        string fileName,
        string description,
        string fileContent,
        string token,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["description"] = description,
            ["public"] = false,
            ["files"] = new JsonObject
            {
                [fileName] = new JsonObject
                {
                    ["content"] = fileContent,
                },
            },
        };

        byte[] body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        HttpResponseData response = await SendGitHubRequestAsync(
            BuildUri($"{baseEndpoint}/gists"),
            HttpMethod.Post,
            token,
            timeout,
            body: body,
            ifNoneMatch: null,
            cancellationToken: cancellationToken);

        EnsureSuccessStatus(response);

        JsonDocument doc = ParseJsonDocument(response.Body, "Create Gist response");
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("id", out JsonElement idEl)
                || idEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idEl.GetString()))
            {
                throw new DictionarySyncException(
                    DictionarySyncErrorKind.InvalidResponse,
                    "GitHub Create Gist response did not contain a valid gist id.");
            }

            return (idEl.GetString()!.Trim(), response.ETag);
        }
    }

    private async Task<string?> PatchGistContentAsync(
        string baseEndpoint,
        string gistId,
        string fileName,
        string fileContent,
        string token,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["files"] = new JsonObject
            {
                [fileName] = new JsonObject
                {
                    ["content"] = fileContent,
                },
            },
        };

        byte[] body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        HttpResponseData response = await SendGitHubRequestAsync(
            BuildUri($"{baseEndpoint}/gists/{Uri.EscapeDataString(gistId)}"),
            HttpMethod.Patch,
            token,
            timeout,
            body: body,
            ifNoneMatch: null,
            cancellationToken: cancellationToken);

        EnsureSuccessStatus(response);
        return response.ETag;
    }

    private async Task<IReadOnlyList<DictionaryEntry>> ExtractDictionaryEntriesFromGistAsync(
        ReadOnlyMemory<byte> responseBody,
        string fileName,
        string token,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        JsonDocument doc = ParseJsonDocument(responseBody, "Gist detail response");
        string? rawContent = null;
        string? rawUrl = null;
        bool isTruncated = false;

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new DictionarySyncException(
                    DictionarySyncErrorKind.InvalidResponse,
                    "GitHub Gist detail response was not a JSON object.");
            }

            if (doc.RootElement.TryGetProperty("files", out JsonElement filesEl)
                && filesEl.ValueKind == JsonValueKind.Object
                && TryGetMatchingFile(filesEl, fileName, out JsonElement fileObj)
                && fileObj.ValueKind == JsonValueKind.Object)
            {
                isTruncated = fileObj.TryGetProperty("truncated", out JsonElement truncEl)
                    && truncEl.ValueKind == JsonValueKind.True;

                if (fileObj.TryGetProperty("raw_url", out JsonElement rawUrlEl)
                    && rawUrlEl.ValueKind == JsonValueKind.String)
                {
                    rawUrl = rawUrlEl.GetString();
                }

                if (fileObj.TryGetProperty("content", out JsonElement contentEl)
                    && contentEl.ValueKind == JsonValueKind.String)
                {
                    rawContent = contentEl.GetString();
                }
            }
        }

        if (isTruncated && !string.IsNullOrWhiteSpace(rawUrl) && Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? rawUri))
        {
            HttpResponseData rawResp = await SendGitHubRequestAsync(
                rawUri,
                HttpMethod.Get,
                token,
                timeout,
                body: ReadOnlyMemory<byte>.Empty,
                ifNoneMatch: null,
                cancellationToken: cancellationToken);
            EnsureSuccessStatus(rawResp);
            rawContent = Encoding.UTF8.GetString(rawResp.Body.Span);
        }

        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return Array.Empty<DictionaryEntry>();
        }

        try
        {
            List<DictionaryEntry>? parsed = JsonSerializer.Deserialize<List<DictionaryEntry>>(
                rawContent,
                DictionaryJsonOptions);
            return parsed ?? [];
        }
        catch (JsonException ex)
        {
            throw new DictionarySyncException(
                DictionarySyncErrorKind.InvalidResponse,
                $"Invalid {fileName} JSON in GitHub Gist: {ex.Message}",
                innerException: ex);
        }
    }

    private async Task PersistMergedEntriesAsync(
        IReadOnlyList<DictionaryEntry> previousLocalEntries,
        IReadOnlyList<DictionaryEntry> mergedEntries,
        CancellationToken cancellationToken)
    {
        Dictionary<Guid, DictionaryEntry> previousById = new(previousLocalEntries.Count);
        foreach (DictionaryEntry existing in previousLocalEntries)
        {
            previousById[existing.Id] = existing;
        }

        foreach (DictionaryEntry merged in mergedEntries)
        {
            if (previousById.TryGetValue(merged.Id, out DictionaryEntry? prev)
                && prev.SyncStatus == SyncStatus.Synced
                && prev.Term == merged.Term
                && prev.Note == merged.Note
                && prev.Enabled == merged.Enabled
                && prev.CreatedAt.ToUnixTimeMilliseconds() == merged.CreatedAt.ToUnixTimeMilliseconds()
                && prev.UpdatedAt.ToUnixTimeMilliseconds() == merged.UpdatedAt.ToUnixTimeMilliseconds()
                && prev.DeletedAt?.ToUnixTimeMilliseconds() == merged.DeletedAt?.ToUnixTimeMilliseconds()
                && prev.Hints.SequenceEqual(merged.Hints, StringComparer.Ordinal))
            {
                continue;
            }

            await _vault.UpsertDictionaryEntryAsync(merged, cancellationToken);
        }
    }

    private async Task<HttpResponseData> SendGitHubRequestAsync(
        Uri endpoint,
        HttpMethod method,
        string token,
        TimeSpan timeout,
        ReadOnlyMemory<byte> body,
        string? ifNoneMatch,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {token}",
            ["Accept"] = "application/vnd.github+json",
            ["X-GitHub-Api-Version"] = GitHubApiVersion,
            ["User-Agent"] = UserAgentValue,
        };

        if (!string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            headers["If-None-Match"] = ifNoneMatch;
        }

        if (!body.IsEmpty)
        {
            headers["Content-Type"] = "application/json";
        }

        var request = new HttpRequestData(
            Endpoint: endpoint,
            Method: method,
            Headers: headers,
            Body: body,
            Timeout: timeout);

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw MapTransportError(ex);
        }
    }

    public static string SerializeDictionaryEntries(IReadOnlyList<DictionaryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return JsonSerializer.Serialize(entries, DictionaryJsonOptions);
    }

    public static DictionarySyncException MapHttpStatus(HttpResponseData response)
    {
        ArgumentNullException.ThrowIfNull(response);
        string? bodyText = response.Body.IsEmpty
            ? null
            : Encoding.UTF8.GetString(response.Body.Span);
        string snippet = string.IsNullOrEmpty(bodyText)
            ? $"HTTP {response.StatusCode}"
            : bodyText.Length <= 240
                ? bodyText
                : bodyText[..240];

        return response.StatusCode switch
        {
            401 => new DictionarySyncException(DictionarySyncErrorKind.AuthInvalid, snippet, response.StatusCode),
            403 when IsRateLimitedResponse(response, bodyText) =>
                new DictionarySyncException(DictionarySyncErrorKind.RateLimited, snippet, response.StatusCode),
            403 => new DictionarySyncException(DictionarySyncErrorKind.AuthInvalid, snippet, response.StatusCode),
            404 => new DictionarySyncException(DictionarySyncErrorKind.GistNotFound, snippet, response.StatusCode),
            429 => new DictionarySyncException(DictionarySyncErrorKind.RateLimited, snippet, response.StatusCode),
            >= 500 and <= 599 =>
                new DictionarySyncException(DictionarySyncErrorKind.ServerError, snippet, response.StatusCode),
            _ => new DictionarySyncException(DictionarySyncErrorKind.Unknown, snippet, response.StatusCode),
        };
    }

    public static DictionarySyncException MapTransportError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is DictionarySyncException syncEx)
        {
            return syncEx;
        }

        if (exception is TimeoutException or TaskCanceledException or OperationCanceledException)
        {
            return new DictionarySyncException(DictionarySyncErrorKind.Timeout, exception.Message, innerException: exception);
        }

        if (exception is SocketException)
        {
            return new DictionarySyncException(DictionarySyncErrorKind.NetworkOffline, exception.Message, innerException: exception);
        }

        if (exception is HttpRequestException httpEx)
        {
            if (httpEx.InnerException is TimeoutException
                || httpEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || httpEx.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return new DictionarySyncException(DictionarySyncErrorKind.Timeout, httpEx.Message, innerException: httpEx);
            }

            return new DictionarySyncException(DictionarySyncErrorKind.NetworkOffline, httpEx.Message, innerException: httpEx);
        }

        if (exception is IOException ioEx)
        {
            if (ioEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || ioEx.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return new DictionarySyncException(DictionarySyncErrorKind.Timeout, ioEx.Message, innerException: ioEx);
            }

            return new DictionarySyncException(DictionarySyncErrorKind.NetworkOffline, ioEx.Message, innerException: ioEx);
        }

        return new DictionarySyncException(DictionarySyncErrorKind.Unknown, exception.Message, innerException: exception);
    }

    private static void EnsureSuccessStatus(HttpResponseData response)
    {
        if (response.StatusCode is < 200 or > 299)
        {
            throw MapHttpStatus(response);
        }
    }

    private static bool IsRateLimitedResponse(HttpResponseData response, string? bodyText)
    {
        string? remaining = response.GetHeader("X-RateLimit-Remaining");
        if (string.Equals(remaining?.Trim(), "0", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(response.GetHeader("Retry-After")))
        {
            return true;
        }

        if (string.IsNullOrEmpty(bodyText))
        {
            return false;
        }

        return bodyText.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || bodyText.Contains("abuse detection", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasMatchingFile(JsonElement filesObject, string fileName) =>
        TryGetMatchingFile(filesObject, fileName, out _);

    private static bool TryGetMatchingFile(JsonElement filesObject, string fileName, out JsonElement value)
    {
        if (filesObject.TryGetProperty(fileName, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in filesObject.EnumerateObject())
        {
            if (prop.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static Uri BuildUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            throw new DictionarySyncException(DictionarySyncErrorKind.Unknown, $"Invalid GitHub Gist URL: {url}");
        }

        return uri;
    }

    private static JsonDocument ParseJsonDocument(ReadOnlyMemory<byte> body, string context)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new DictionarySyncException(
                DictionarySyncErrorKind.InvalidResponse,
                $"Failed to parse {context}: {ex.Message}",
                innerException: ex);
        }
    }

    private sealed class SyncStatusJsonConverter : JsonConverter<SyncStatus>
    {
        public override SyncStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? value = reader.GetString();
            return FlowmingoEnumExtensions.ParseSyncStatus(value) ?? SyncStatus.LocalOnly;
        }

        public override void Write(Utf8JsonWriter writer, SyncStatus value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToWireValue());
    }

    private sealed class UtcDateTimeOffsetJsonConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetDateTimeOffset().ToUniversalTime();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    }
}
