using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.WinKit.Settings;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class SettingsAndDictionaryStoreTests
{
    [Fact]
    public void JsonAppSettingsStore_DefaultsAndRoundTripPersistence()
    {
        using var temp = new TempTestDirectory();
        string settingsPath = temp.Combine("config", "settings.json");
        var store = new JsonAppSettingsStore(settingsPath);

        // Missing file returns sensible defaults.
        AppSettings defaults = store.Load();
        Assert.Equal(GeminiModelPresets.DefaultModel, defaults.Model);
        Assert.Equal("gemini-3.5-flash-lite", defaults.Model);
        Assert.Equal(TriggerKeyPreset.RightAlt, defaults.TriggerKey);
        Assert.Equal(HotkeyTriggerKey.RightAlt, defaults.ResolveHotkeyTriggerKey());
        Assert.True(defaults.DisableThinking);
        Assert.False(defaults.LaunchAtStartup);

        AppSettings custom = new()
        {
            Model = "gemini-3.8-flash",
            TriggerKey = TriggerKeyPreset.Custom,
            CustomTriggerVkCode = 0x7C,
            PreferredMicrophoneId = "usb-mic-01",
            LaunchAtStartup = true,
            DisableThinking = false,
            RestoreClipboardAfterPaste = false,
        };

        store.Save(custom);
        Assert.True(File.Exists(settingsPath));

        AppSettings reloaded = store.Load();
        Assert.Equal(custom, reloaded);
        Assert.Equal(0x7C, reloaded.ResolveHotkeyTriggerKey().VirtualKeyCode);

        AppSettings rightCtrl = reloaded with { TriggerKey = TriggerKeyPreset.RightCtrl };
        Assert.Equal(HotkeyTriggerKey.RightCtrl, rightCtrl.ResolveHotkeyTriggerKey());
    }

    [Fact]
    public void JsonAppSettingsStore_CorruptJson_FallsBackToDefaultsSafely()
    {
        using var temp = new TempTestDirectory();
        string settingsPath = temp.Combine("settings.json");
        File.WriteAllText(settingsPath, "{ not valid json !!!");

        var store = new JsonAppSettingsStore(settingsPath);
        AppSettings loaded = store.Load();

        Assert.Equal(GeminiModelPresets.DefaultModel, loaded.Model);
        Assert.Equal(TriggerKeyPreset.RightAlt, loaded.TriggerKey);
    }

    [Fact]
    public void DictionaryAliasParser_SplitsCommaFullwidthAndIdeographicComma_TrimsAndDeduplicates()
    {
        IReadOnlyList<string> parsed = DictionaryAliasParser.ParseAliases(
            "  K8s , 庫伯內特斯，k8s、  Kube  ,, 、 kube ");

        Assert.Equal(["K8s", "庫伯內特斯", "Kube"], parsed);
        Assert.Empty(DictionaryAliasParser.ParseAliases(null));
        Assert.Empty(DictionaryAliasParser.ParseAliases("  , ， 、 "));
    }

    [Fact]
    public async Task ProtectedFileApiKeyStore_EncryptsOnDiskAndRoundTripsCleanly()
    {
        using var temp = new TempTestDirectory();
        string secretPath = temp.Combine("secrets", "gemini.key.bin");
        var protector = new FakeDataProtector();
        var store = new ProtectedFileApiKeyStore(secretPath, protector);

        Assert.False(await store.HasApiKeyAsync());
        Assert.Null(await store.GetApiKeyAsync());

        const string secret = "AIzaSyFlowmingoSecretKey123456";
        await store.SaveApiKeyAsync($"  {secret}  ");

        Assert.True(await store.HasApiKeyAsync());
        Assert.True(File.Exists(secretPath));

        // Raw file on disk must not contain plaintext secret.
        string rawDiskText = await File.ReadAllTextAsync(secretPath);
        Assert.DoesNotContain(secret, rawDiskText, StringComparison.Ordinal);

        string? loaded = await store.GetApiKeyAsync();
        Assert.Equal(secret, loaded);

        await store.DeleteApiKeyAsync();
        Assert.False(await store.HasApiKeyAsync());
        Assert.Null(await store.GetApiKeyAsync());
    }
}
