using System.Text;
using System.Text.Json.Nodes;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.Core.Storage;
using Flowmingo.Core.Sync;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Delivery;
using Flowmingo.WinKit.Settings;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class DictionarySyncControllerTests
{
    [Fact]
    public async Task RapidTenLocalMutations_MakeZeroImmediateHttpCalls_ThenSingleFiveMinuteTickFlushesInOnePatch()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using SyncTestHarness harness = CreateHarness(temp, vault);

        await harness.Controller.SaveGistTokenAsync("ghp_controller_batch_token");
        Assert.True(harness.Controller.HasGistToken);

        // Bind an existing Gist ID so we test the steady-state 5-minute batch cycle.
        await harness.Controller.UpdateSettingsAsync(harness.Controller.Settings with
        {
            GistId = "gist-steady-1",
            GistLastETag = "\"etag-0\"",
            GistSyncEnabled = true,
        });

        string currentRemoteJson = "[]";
        string currentRemoteEtag = "\"etag-0\"";
        int patchCount = 0;

        harness.HttpClient.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.Endpoint.AbsolutePath == "/gists/gist-steady-1")
            {
                if (req.Headers.TryGetValue("If-None-Match", out string? inm) && inm == currentRemoteEtag)
                {
                    return Task.FromResult(new HttpResponseData(
                        304,
                        ReadOnlyMemory<byte>.Empty,
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ETag"] = currentRemoteEtag }));
                }

                return Task.FromResult(GistDetailResponse("gist-steady-1", currentRemoteJson, etag: currentRemoteEtag));
            }

            if (req.Method == HttpMethod.Patch && req.Endpoint.AbsolutePath == "/gists/gist-steady-1")
            {
                patchCount++;
                JsonObject patchBody = JsonNode.Parse(Encoding.UTF8.GetString(req.Body.Span))!.AsObject();
                currentRemoteJson = patchBody["files"]!["flowmingo-dictionary.json"]!["content"]!.GetValue<string>();
                currentRemoteEtag = $"\"etag-{patchCount}\"";
                return Task.FromResult(GistDetailResponse("gist-steady-1", currentRemoteJson, etag: currentRemoteEtag));
            }

            throw new Xunit.Sdk.XunitException($"Unexpected HTTP call: {req.Method} {req.Endpoint}");
        };

        // Perform 10 rapid local mutations: 8 adds + 1 edit + 1 delete.
        List<Guid> ids = [];
        for (int i = 0; i < 8; i++)
        {
            Guid id = Guid.NewGuid();
            ids.Add(id);
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await harness.Controller.SaveDictionaryEntryAsync(new DictionaryEntry
            {
                Id = id,
                Term = $"Term{i}",
                Hints = [$"alias{i}"],
                Enabled = true,
            });
        }

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Controller.SaveDictionaryEntryAsync(new DictionaryEntry
        {
            Id = ids[2],
            Term = "Term2Updated",
            Hints = ["alias2", "extra"],
            Enabled = true,
        });

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await harness.Controller.DeleteDictionaryEntryAsync(ids[0]);

        // Strict invariant: 10 rapid edits MUST trigger ZERO immediate HTTP requests!
        Assert.Empty(harness.HttpClient.Requests);
        Assert.True(await vault.HasPendingDictionarySyncAsync());
        Assert.Equal(7, harness.Controller.DictionaryEntries.Count);

        // Now simulate the 5-minute scheduled tick -> flushes ALL 10 mutations in 1 single PATCH!
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        DictionarySyncResult? tickResult = await harness.Controller.RunScheduledDictionarySyncTickAsync();

        Assert.NotNull(tickResult);
        Assert.True(tickResult.PushedToRemote);
        Assert.Equal(1, patchCount);
        Assert.Equal(7, tickResult.ActiveEntryCount);
        Assert.Equal(1, tickResult.TombstoneCount);
        Assert.False(await vault.HasPendingDictionarySyncAsync());
        Assert.Equal("\"etag-1\"", harness.Controller.Settings.GistLastETag);
        Assert.Equal(harness.Clock.UtcNow, harness.Controller.LastDictionarySyncAt);
        Assert.False(harness.Controller.IsDictionarySyncing);

        // Next 5-minute tick with NO local edits -> sends conditional If-None-Match GET -> 304 Not Modified, 0 PATCH!
        harness.HttpClient.Requests.Clear();
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        DictionarySyncResult? secondTick = await harness.Controller.RunScheduledDictionarySyncTickAsync();

        Assert.NotNull(secondTick);
        Assert.True(secondTick.NotModified);
        Assert.False(secondTick.PushedToRemote);
        Assert.Equal(1, patchCount); // Still only 1 PATCH total!
        HttpRequestData etagReq = Assert.Single(harness.HttpClient.Requests);
        Assert.Equal(HttpMethod.Get, etagReq.Method);
        Assert.Equal("\"etag-1\"", etagReq.Headers["If-None-Match"]);
    }

    [Fact]
    public async Task ManualSyncNow_AndOfflineZeroLossRecovery_WorkCleanly()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using SyncTestHarness harness = CreateHarness(temp, vault);

        await harness.Controller.SaveGistTokenAsync("ghp_manual_token");
        harness.NetworkMonitor.SetConnectivity(NetworkConnectivity.Offline);

        // Local edits while offline stay safely persisted as pendingUpload with 0 network calls.
        Guid id = Guid.NewGuid();
        await harness.Controller.SaveDictionaryEntryAsync(new DictionaryEntry
        {
            Id = id,
            Term = "OfflineTerm",
            Hints = ["離線詞"],
            Enabled = true,
        });

        Assert.Null(await harness.Controller.RunScheduledDictionarySyncTickAsync());
        Assert.Null(await harness.Controller.SyncDictionaryNowAsync(manual: true));
        Assert.Empty(harness.HttpClient.Requests);
        Assert.Contains("離線", harness.Controller.DictionarySyncStatus, StringComparison.Ordinal);
        Assert.True(await vault.HasPendingDictionarySyncAsync());

        // Go back online and trigger manual Sync Now -> auto-creates Secret Gist and flushes pending entry.
        harness.NetworkMonitor.SetConnectivity(NetworkConnectivity.Online);
        harness.HttpClient.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.Endpoint.PathAndQuery == "/gists?per_page=100")
            {
                return Task.FromResult(new HttpResponseData(200, "[]"u8.ToArray()));
            }

            if (req.Method == HttpMethod.Post && req.Endpoint.AbsolutePath == "/gists")
            {
                return Task.FromResult(GistDetailResponse("auto-created-id", "[]", statusCode: 201, etag: "\"etag-created\""));
            }

            throw new Xunit.Sdk.XunitException($"Unexpected HTTP call: {req.Method} {req.Endpoint}");
        };

        DictionarySyncResult? result = await harness.Controller.SyncDictionaryNowAsync(manual: true);
        Assert.NotNull(result);
        Assert.True(result.CreatedNewGist);
        Assert.Equal("auto-created-id", result.GistId);
        Assert.Equal("auto-created-id", harness.Controller.Settings.GistId);
        Assert.Equal("\"etag-created\"", harness.Controller.Settings.GistLastETag);
        Assert.False(await vault.HasPendingDictionarySyncAsync());
    }

    [Fact]
    public async Task ScheduledTick_SkipsSilentlyWhenNoTokenOrAutoSyncDisabled()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using SyncTestHarness harness = CreateHarness(temp, vault);

        // No token -> silent skip.
        Assert.Null(await harness.Controller.RunScheduledDictionarySyncTickAsync());
        Assert.Empty(harness.HttpClient.Requests);

        // Token present, but GistSyncEnabled == false -> scheduled tick skips, manual sync still allowed!
        await harness.Controller.SaveGistTokenAsync("ghp_disabled_auto");
        await harness.Controller.UpdateSettingsAsync(harness.Controller.Settings with { GistSyncEnabled = false });

        Assert.Null(await harness.Controller.RunScheduledDictionarySyncTickAsync());
        Assert.Empty(harness.HttpClient.Requests);
    }

    [Fact]
    public async Task InitializeAsync_TriggersBestEffortBackgroundSyncWhenConfiguredAndOnline()
    {
        using var temp = new TempTestDirectory();
        using var vault = new SqliteRecordingVault(temp.Combine("flowmingo.sqlite"), temp.Combine("recordings"));
        using SyncTestHarness harness = CreateHarness(temp, vault);

        await harness.GistTokenStore.SaveGistTokenAsync("ghp_startup_token");
        harness.SettingsStore.Save(new AppSettings
        {
            GistSyncEnabled = true,
            GistId = "gist-startup",
            GistLastETag = "\"etag-start\"",
        });

        var startupSyncCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HttpClient.Handler = (req, _) =>
        {
            startupSyncCompleted.TrySetResult();
            return Task.FromResult(new HttpResponseData(
                304,
                ReadOnlyMemory<byte>.Empty,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ETag"] = "\"etag-start\"" }));
        };

        await harness.Controller.InitializeAsync();
        Assert.True(harness.Controller.HasGistToken);

        await startupSyncCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(harness.HttpClient.Requests);
    }

    [Fact]
    public async Task ProtectedFileGistTokenStore_EncryptsOnDiskAndRoundTrips()
    {
        using var temp = new TempTestDirectory();
        string tokenPath = temp.Combine("secrets", "github-gist-token.dpapi");
        var store = new ProtectedFileGistTokenStore(tokenPath, new FakeDataProtector());

        Assert.False(await store.HasGistTokenAsync());
        await store.SaveGistTokenAsync("  ghp_SuperSecretToken999  ");
        Assert.True(await store.HasGistTokenAsync());

        string rawDisk = await File.ReadAllTextAsync(tokenPath);
        Assert.DoesNotContain("ghp_SuperSecretToken999", rawDisk, StringComparison.Ordinal);
        Assert.Equal("ghp_SuperSecretToken999", await store.GetGistTokenAsync());

        await store.DeleteGistTokenAsync();
        Assert.False(await store.HasGistTokenAsync());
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
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(etag))
        {
            headers["ETag"] = etag;
        }

        return new HttpResponseData(statusCode, Encoding.UTF8.GetBytes(envelope.ToJsonString()), headers);
    }

    private static SyncTestHarness CreateHarness(TempTestDirectory temp, IRecordingVault vault) =>
        new(temp, vault);

    private sealed class SyncTestHarness : IDisposable
    {
        public SyncTestHarness(TempTestDirectory temp, IRecordingVault vault)
        {
            Clock = new FakeClock();
            var provider = new FakeTranscriptionProvider();
            var audioCapture = new FakeWinAudioCaptureEngine();
            var focusDetector = new FakeWinFocusDetector();
            var clipboard = new FakeClipboardAdapter();
            var inputSim = new FakeInputSimulator(clipboard);
            var paster = new TransientClipboardPaster(clipboard, inputSim, focusDetector.GetFocusSnapshotAsync);
            var protector = new FakeDataProtector();
            var apiKeyStore = new ProtectedFileApiKeyStore(temp.Combine("gemini.key.dpapi"), protector);
            GistTokenStore = new ProtectedFileGistTokenStore(temp.Combine("github-gist-token.dpapi"), protector);
            SettingsStore = new JsonAppSettingsStore(temp.Combine("settings.json"));
            NetworkMonitor = new FakeNetworkMonitor();
            HttpClient = new FakeHttpClientAdapter();
            var syncEngine = new GitHubGistDictionarySyncEngine(vault, HttpClient, GistTokenStore, Clock);

            var deps = new FlowmingoAppControllerDependencies(
                vault: vault,
                provider: provider,
                audioCapture: audioCapture,
                focusDetector: focusDetector,
                textInserter: paster,
                clipboard: clipboard,
                apiKeyStore: apiKeyStore,
                settingsStore: SettingsStore,
                networkMonitor: NetworkMonitor,
                clock: Clock,
                gistTokenStore: GistTokenStore,
                dictionarySyncEngine: syncEngine);

            Controller = new FlowmingoAppController(deps);
        }

        public FlowmingoAppController Controller { get; }
        public FakeClock Clock { get; }
        public FakeHttpClientAdapter HttpClient { get; }
        public FakeNetworkMonitor NetworkMonitor { get; }
        public ProtectedFileGistTokenStore GistTokenStore { get; }
        public JsonAppSettingsStore SettingsStore { get; }

        public void Dispose()
        {
            Controller.Dispose();
            NetworkMonitor.Dispose();
        }
    }
}
