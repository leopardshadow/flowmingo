using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Flowmingo.Core.Models;
using Flowmingo.Core.Prompt;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Storage;
using Flowmingo.Core.Sync;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class GitHubGistDictionarySyncEngineTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SqliteMigration_FromLegacySchemaWithoutDeletedAt_IsIdempotentAndSupportsTombstones()
    {
        using var temp = new TempVaultDirectory();
        Guid legacyId = Guid.Parse("10101010-1010-1010-1010-101010101010");

        // Create a pre-migration database WITHOUT the deleted_at column.
        string connString = new SqliteConnectionStringBuilder
        {
            DataSource = temp.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        using (var conn = new SqliteConnection(connString))
        {
            await conn.OpenAsync();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE dictionary_entries (
                    id TEXT PRIMARY KEY NOT NULL,
                    term TEXT NOT NULL,
                    hints TEXT NOT NULL DEFAULT '[]',
                    note TEXT,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    sync_status TEXT NOT NULL DEFAULT 'localOnly'
                );
                INSERT INTO dictionary_entries (id, term, hints, note, enabled, created_at, updated_at, sync_status)
                VALUES (@id, 'LegacyCustomTerm', '["佛羅明哥"]', 'legacy', 1, @ts, @ts, 'localOnly');
                """;
            cmd.Parameters.AddWithValue("@id", legacyId.ToString("D"));
            cmd.Parameters.AddWithValue("@ts", BaseTime.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync();
        }

        // Open vault (triggers migration), then close and reopen to verify idempotency.
        using (var vault = temp.CreateVault())
        {
            IReadOnlyList<DictionaryEntry> active = await vault.GetDictionaryEntriesAsync();
            DictionaryEntry loaded = Assert.Single(active);
            Assert.Equal(legacyId, loaded.Id);
            Assert.Equal("LegacyCustomTerm", loaded.Term);
            Assert.Null(loaded.DeletedAt);

            // Soft-delete converts to tombstone instead of hard deleting.
            DateTimeOffset deleteTime = BaseTime.AddMinutes(5);
            await vault.DeleteDictionaryEntryAsync(legacyId, deleteTime);

            Assert.Empty(await vault.GetDictionaryEntriesAsync(enabledOnly: false));
            Assert.Empty(await vault.GetDictionaryEntriesAsync(enabledOnly: true));
            Assert.True(await vault.HasPendingDictionarySyncAsync());

            string exportedJson = await vault.ExportDictionaryJsonAsync();
            Assert.DoesNotContain("LegacyCustomTerm", exportedJson, StringComparison.Ordinal);

            IReadOnlyList<DictionaryEntry> allIncludingDeleted = await vault.GetAllDictionaryEntriesIncludingDeletedAsync();
            DictionaryEntry tombstone = Assert.Single(allIncludingDeleted);
            Assert.Equal(legacyId, tombstone.Id);
            Assert.False(tombstone.Enabled);
            Assert.Equal(SyncStatus.PendingUpload, tombstone.SyncStatus);
            Assert.Equal(deleteTime.ToUnixTimeMilliseconds(), tombstone.DeletedAt!.Value.ToUnixTimeMilliseconds());
            Assert.Equal(deleteTime.ToUnixTimeMilliseconds(), tombstone.UpdatedAt.ToUnixTimeMilliseconds());

            // PromptBuilder MUST NEVER inject soft-deleted entries even if passed directly!
            string promptFromVault = PromptBuilder.BuildSystemPrompt(await vault.GetDictionaryEntriesAsync(enabledOnly: true));
            string promptFromAll = PromptBuilder.BuildSystemPrompt(allIncludingDeleted);
            Assert.DoesNotContain("LegacyCustomTerm", promptFromVault, StringComparison.Ordinal);
            Assert.DoesNotContain("LegacyCustomTerm", promptFromAll, StringComparison.Ordinal);
            Assert.DoesNotContain("佛羅明哥", promptFromAll, StringComparison.Ordinal);
            Assert.Contains("<personal_dictionary>\n(無)\n</personal_dictionary>", promptFromAll, StringComparison.Ordinal);
        }

        // Second open on already-migrated DB must succeed cleanly and preserve tombstone.
        using (var reopened = temp.CreateVault())
        {
            Assert.Empty(await reopened.GetDictionaryEntriesAsync());
            Assert.Single(await reopened.GetAllDictionaryEntriesIncludingDeletedAsync());
        }
    }

    [Fact]
    public async Task SyncAsync_AutoDiscoversSecretGist_PrefersPrivateAndMostRecent_AndMergesWithoutRedundantPatch()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var clock = new FakeClock(BaseTime.AddHours(1));
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_secret_token_123");

        Guid remoteId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        string remoteDictJson = $$"""
            [
              {
                "id": "{{remoteId:D}}",
                "term": "Flowmingo",
                "hints": ["佛羅明哥"],
                "note": "Synced from macOS",
                "enabled": true,
                "createdAt": "2026-06-01T12:00:00.000Z",
                "updatedAt": "2026-06-01T12:05:00.000Z",
                "syncStatus": "synced"
              }
            ]
            """;

        http.Handler = (req, _) =>
        {
            AssertGitHubHeaders(req, "ghp_secret_token_123");

            if (req.Method == HttpMethod.Get && req.Endpoint.PathAndQuery == "/gists?per_page=100")
            {
                string listJson = """
                    [
                      {
                        "id": "public-newest-gist",
                        "public": true,
                        "updated_at": "2026-06-01T12:59:00Z",
                        "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
                      },
                      {
                        "id": "secret-older-gist",
                        "public": false,
                        "updated_at": "2026-06-01T12:00:00Z",
                        "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
                      },
                      {
                        "id": "secret-newest-gist",
                        "public": false,
                        "updated_at": "2026-06-01T12:30:00Z",
                        "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
                      }
                    ]
                    """;
                return Task.FromResult(JsonResponse(200, listJson));
            }

            if (req.Method == HttpMethod.Get && req.Endpoint.AbsolutePath == "/gists/secret-newest-gist")
            {
                return Task.FromResult(GistDetailResponse("secret-newest-gist", remoteDictJson, etag: "\"etag-v1\""));
            }

            throw new Xunit.Sdk.XunitException($"Unexpected HTTP request: {req.Method} {req.Endpoint}");
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider, clock);
        DictionarySyncResult result = await engine.SyncAsync(new GistSyncConfiguration(GistId: null));

        Assert.Equal("secret-newest-gist", result.GistId);
        Assert.Equal("\"etag-v1\"", result.ETag);
        Assert.True(result.DiscoveredExistingGist);
        Assert.False(result.CreatedNewGist);
        Assert.False(result.NotModified);
        Assert.False(result.PushedToRemote); // Remote already has latest, so NO PATCH!
        Assert.Equal(1, result.ActiveEntryCount);
        Assert.Equal(0, result.TombstoneCount);
        Assert.DoesNotContain(http.SentRequests, r => r.Method == HttpMethod.Patch);

        IReadOnlyList<DictionaryEntry> localAfter = await vault.GetDictionaryEntriesAsync();
        DictionaryEntry synced = Assert.Single(localAfter);
        Assert.Equal(remoteId, synced.Id);
        Assert.Equal("Flowmingo", synced.Term);
        Assert.Equal(SyncStatus.Synced, synced.SyncStatus);
        Assert.False(await vault.HasPendingDictionarySyncAsync());
    }

    [Fact]
    public async Task SyncAsync_WhenNoMatchingGistExists_CreatesSecretGistWithPublicFalse()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var clock = new FakeClock(BaseTime.AddHours(1));
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_create_token");

        Guid localId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
        {
            Id = localId,
            Term = "WASAPI",
            Hints = ["瓦薩比"],
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime,
            SyncStatus = SyncStatus.PendingUpload,
        });

        string? capturedPostBody = null;
        http.Handler = (req, _) =>
        {
            AssertGitHubHeaders(req, "ghp_create_token");

            if (req.Method == HttpMethod.Get && req.Endpoint.PathAndQuery == "/gists?per_page=100")
            {
                return Task.FromResult(JsonResponse(200, "[]"));
            }

            if (req.Method == HttpMethod.Post && req.Endpoint.AbsolutePath == "/gists")
            {
                capturedPostBody = Encoding.UTF8.GetString(req.Body.Span);
                return Task.FromResult(GistDetailResponse("newly-created-secret-gist", "[]", statusCode: 201, etag: "\"etag-new\""));
            }

            throw new Xunit.Sdk.XunitException($"Unexpected HTTP request: {req.Method} {req.Endpoint}");
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider, clock);
        DictionarySyncResult result = await engine.SyncAsync(new GistSyncConfiguration(GistId: null));

        Assert.Equal("newly-created-secret-gist", result.GistId);
        Assert.Equal("\"etag-new\"", result.ETag);
        Assert.True(result.CreatedNewGist);
        Assert.False(result.DiscoveredExistingGist);
        Assert.True(result.PushedToRemote);
        Assert.Equal(1, result.ActiveEntryCount);

        Assert.NotNull(capturedPostBody);
        JsonObject postObj = JsonNode.Parse(capturedPostBody)!.AsObject();
        Assert.False(postObj["public"]!.GetValue<bool>());
        Assert.Equal(GitHubGistDictionarySyncEngine.DefaultGistDescription, postObj["description"]!.GetValue<string>());

        string uploadedFileContent = postObj["files"]!["flowmingo-dictionary.json"]!["content"]!.GetValue<string>();
        JsonArray uploadedEntries = JsonNode.Parse(uploadedFileContent)!.AsArray();
        JsonObject firstEntry = Assert.Single(uploadedEntries)!.AsObject();
        Assert.Equal(localId.ToString("D"), firstEntry["id"]!.GetValue<string>());
        Assert.Equal("WASAPI", firstEntry["term"]!.GetValue<string>());
        Assert.Equal("synced", firstEntry["syncStatus"]!.GetValue<string>());
        Assert.False(firstEntry.ContainsKey("deletedAt"));

        Assert.False(await vault.HasPendingDictionarySyncAsync());
    }

    [Fact]
    public async Task SyncAsync_WithLastETagAndNoPendingChanges_Returns304ShortCircuitWithZeroPatches()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var clock = new FakeClock(BaseTime.AddHours(2));
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_etag_token");

        await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
        {
            Id = Guid.NewGuid(),
            Term = "Flowmingo",
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime,
            SyncStatus = SyncStatus.Synced,
        });

        http.Handler = (req, _) =>
        {
            AssertGitHubHeaders(req, "ghp_etag_token");
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal("/gists/gist-123", req.Endpoint.AbsolutePath);
            Assert.True(req.Headers.TryGetValue("If-None-Match", out string? inm));
            Assert.Equal("\"etag-v5\"", inm);

            return Task.FromResult(new HttpResponseData(
                (int)HttpStatusCode.NotModified,
                ReadOnlyMemory<byte>.Empty,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ETag"] = "\"etag-v5\"" }));
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider, clock);
        DictionarySyncResult result = await engine.SyncAsync(
            new GistSyncConfiguration(GistId: "gist-123", LastETag: "\"etag-v5\""));

        Assert.True(result.NotModified);
        Assert.False(result.PushedToRemote);
        Assert.Equal("\"etag-v5\"", result.ETag);
        Assert.Equal(1, result.ActiveEntryCount);
        Assert.Equal(0, result.LocalChangesApplied);
        Assert.Single(http.SentRequests);
    }

    [Fact]
    public async Task SyncAsync_BatchesTenLocalEditsAndTombstonesIntoSinglePatchRequest()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var clock = new FakeClock(BaseTime.AddHours(3));
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_batch_token");

        List<Guid> ids = [];
        for (int i = 0; i < 10; i++)
        {
            Guid id = Guid.NewGuid();
            ids.Add(id);
            await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
            {
                Id = id,
                Term = $"Term{i}",
                Hints = [$"Hint{i}"],
                Enabled = true,
                CreatedAt = BaseTime.AddSeconds(i),
                UpdatedAt = BaseTime.AddSeconds(i),
                SyncStatus = SyncStatus.PendingUpload,
            });
        }

        // Soft-delete two of them to verify tombstones are included in the same batch PATCH.
        await vault.DeleteDictionaryEntryAsync(ids[0], BaseTime.AddMinutes(1));
        await vault.DeleteDictionaryEntryAsync(ids[1], BaseTime.AddMinutes(2));

        int patchCount = 0;
        string? patchedContent = null;
        http.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.Endpoint.AbsolutePath == "/gists/gist-batch")
            {
                // Because local has pendingUpload, engine MUST NOT send If-None-Match!
                Assert.False(req.Headers.ContainsKey("If-None-Match"));
                return Task.FromResult(GistDetailResponse("gist-batch", "[]", etag: "\"etag-old\""));
            }

            if (req.Method == HttpMethod.Patch && req.Endpoint.AbsolutePath == "/gists/gist-batch")
            {
                patchCount++;
                JsonObject patchObj = JsonNode.Parse(Encoding.UTF8.GetString(req.Body.Span))!.AsObject();
                patchedContent = patchObj["files"]!["flowmingo-dictionary.json"]!["content"]!.GetValue<string>();
                return Task.FromResult(GistDetailResponse("gist-batch", patchedContent, etag: "\"etag-new\""));
            }

            throw new Xunit.Sdk.XunitException($"Unexpected HTTP request: {req.Method} {req.Endpoint}");
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider, clock);
        DictionarySyncResult result = await engine.SyncAsync(
            new GistSyncConfiguration(GistId: "gist-batch", LastETag: "\"etag-old\""));

        Assert.Equal(1, patchCount);
        Assert.True(result.PushedToRemote);
        Assert.Equal("\"etag-new\"", result.ETag);
        Assert.Equal(8, result.ActiveEntryCount);
        Assert.Equal(2, result.TombstoneCount);
        Assert.False(await vault.HasPendingDictionarySyncAsync());

        Assert.NotNull(patchedContent);
        JsonArray arr = JsonNode.Parse(patchedContent)!.AsArray();
        Assert.Equal(10, arr.Count);
        Assert.Equal(2, arr.Count(n => n!.AsObject()["deletedAt"] is not null));
    }

    [Fact]
    public async Task SyncAsync_ConcurrentCalls_EnforceSingleFlightLock()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var clock = new FakeClock(BaseTime);
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_single_flight");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;

        http.Handler = async (req, ct) =>
        {
            Interlocked.Increment(ref requestCount);
            await gate.Task.WaitAsync(ct);
            return new HttpResponseData(
                304,
                ReadOnlyMemory<byte>.Empty,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ETag"] = "\"etag-sf\"" });
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider, clock);
        var config = new GistSyncConfiguration(GistId: "gist-sf", LastETag: "\"etag-sf\"");

        Task<DictionarySyncResult>[] tasks = Enumerable.Range(0, 5)
            .Select(_ => engine.SyncAsync(config))
            .ToArray();

        // Give all 5 callers time to hit the single-flight lock before releasing the single HTTP call.
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref requestCount));

        gate.SetResult();
        DictionarySyncResult[] results = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref requestCount));
        Assert.All(results, r => Assert.True(r.NotModified));
    }

    [Theory]
    [InlineData(401, null, "{\"message\":\"Bad credentials\"}", DictionarySyncErrorKind.AuthInvalid)]
    [InlineData(403, null, "{\"message\":\"Resource not accessible by personal access token\"}", DictionarySyncErrorKind.AuthInvalid)]
    [InlineData(403, "0", "{\"message\":\"API rate limit exceeded\"}", DictionarySyncErrorKind.RateLimited)]
    [InlineData(404, null, "{\"message\":\"Not Found\"}", DictionarySyncErrorKind.GistNotFound)]
    [InlineData(429, "0", "{\"message\":\"Too Many Requests\"}", DictionarySyncErrorKind.RateLimited)]
    [InlineData(503, null, "{\"message\":\"Service Unavailable\"}", DictionarySyncErrorKind.ServerError)]
    public async Task SyncAsync_HttpErrors_MapErrorKindAndPreservePendingLocalChanges(
        int statusCode,
        string? rateLimitRemaining,
        string responseBody,
        DictionarySyncErrorKind expectedKind)
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_err_token");

        Guid localId = Guid.NewGuid();
        await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
        {
            Id = localId,
            Term = "ProtectedTerm",
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime,
            SyncStatus = SyncStatus.PendingUpload,
        });

        http.Handler = (_, _) =>
        {
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            if (rateLimitRemaining is not null)
            {
                headers["X-RateLimit-Remaining"] = rateLimitRemaining;
            }

            return Task.FromResult(new HttpResponseData(statusCode, Encoding.UTF8.GetBytes(responseBody), headers));
        };

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider);
        DictionarySyncException ex = await Assert.ThrowsAsync<DictionarySyncException>(
            () => engine.SyncAsync(new GistSyncConfiguration(GistId: "gist-err")));

        Assert.Equal(expectedKind, ex.Kind);
        Assert.Equal(statusCode, ex.HttpStatusCode);

        // Zero Data Loss: local pendingUpload entry MUST remain untouched!
        Assert.True(await vault.HasPendingDictionarySyncAsync());
        DictionaryEntry? preserved = await vault.GetDictionaryEntryAsync(localId);
        Assert.NotNull(preserved);
        Assert.Equal(SyncStatus.PendingUpload, preserved.SyncStatus);
    }

    [Fact]
    public async Task SyncAsync_OfflineAndTimeoutErrors_MapProperlyAndPreservePendingLocalChanges()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var http = new FakeHttpClientAdapter();
        var tokenProvider = new FakeGistTokenProvider("ghp_net_token");

        Guid localId = Guid.NewGuid();
        await vault.UpsertDictionaryEntryAsync(new DictionaryEntry
        {
            Id = localId,
            Term = "OfflineSafeTerm",
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime,
            SyncStatus = SyncStatus.PendingUpload,
        });

        var engine = new GitHubGistDictionarySyncEngine(vault, http, tokenProvider);

        http.Handler = (_, _) => throw new HttpRequestException("No such host is known.");
        DictionarySyncException offlineEx = await Assert.ThrowsAsync<DictionarySyncException>(
            () => engine.SyncAsync(new GistSyncConfiguration(GistId: "gist-offline")));
        Assert.Equal(DictionarySyncErrorKind.NetworkOffline, offlineEx.Kind);
        Assert.True(await vault.HasPendingDictionarySyncAsync());

        http.Handler = (_, _) => throw new TimeoutException("Timed out");
        DictionarySyncException timeoutEx = await Assert.ThrowsAsync<DictionarySyncException>(
            () => engine.SyncAsync(new GistSyncConfiguration(GistId: "gist-offline")));
        Assert.Equal(DictionarySyncErrorKind.Timeout, timeoutEx.Kind);
        Assert.True(await vault.HasPendingDictionarySyncAsync());

        // Missing token makes 0 HTTP requests.
        http.SentRequests.Clear();
        tokenProvider.Token = null;
        DictionarySyncException missingEx = await Assert.ThrowsAsync<DictionarySyncException>(
            () => engine.SyncAsync(new GistSyncConfiguration(GistId: "gist-offline")));
        Assert.Equal(DictionarySyncErrorKind.MissingToken, missingEx.Kind);
        Assert.Empty(http.SentRequests);
    }

    private static void AssertGitHubHeaders(HttpRequestData req, string expectedToken)
    {
        Assert.True(req.Headers.TryGetValue("Authorization", out string? auth));
        Assert.Equal($"Bearer {expectedToken}", auth);
        Assert.True(req.Headers.TryGetValue("Accept", out string? accept));
        Assert.Equal("application/vnd.github+json", accept);
        Assert.True(req.Headers.TryGetValue("X-GitHub-Api-Version", out string? apiVersion));
        Assert.Equal("2022-11-28", apiVersion);
        Assert.True(req.Headers.TryGetValue("User-Agent", out string? ua));
        Assert.Equal("Flowmingo", ua);
    }

    private static HttpResponseData JsonResponse(int statusCode, string json, string? etag = null)
    {
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(etag))
        {
            headers["ETag"] = etag;
        }

        return new HttpResponseData(statusCode, Encoding.UTF8.GetBytes(json), headers);
    }

    private static HttpResponseData GistDetailResponse(
        string gistId,
        string dictionaryJsonContent,
        int statusCode = 200,
        string? etag = null)
    {
        var envelope = new JsonObject
        {
            ["id"] = gistId,
            ["public"] = false,
            ["files"] = new JsonObject
            {
                ["flowmingo-dictionary.json"] = new JsonObject
                {
                    ["filename"] = "flowmingo-dictionary.json",
                    ["content"] = dictionaryJsonContent,
                    ["truncated"] = false,
                },
            },
        };
        return JsonResponse(statusCode, envelope.ToJsonString(), etag);
    }

    private sealed class FakeGistTokenProvider(string? token) : IGistTokenProvider
    {
        public string? Token { get; set; } = token;

        public Task<string?> GetGistTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Token);
    }
}
