using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Retry;
using Flowmingo.Core.Sync;

namespace Flowmingo.WinKit.Settings;

public enum TriggerKeyPreset
{
    RightAlt,
    RightCtrl,
    Custom,
}

public sealed record AppSettings
{
    public string Model { get; init; } = GeminiModelPresets.DefaultModel;
    public TriggerKeyPreset TriggerKey { get; init; } = TriggerKeyPreset.RightAlt;
    public int CustomTriggerVkCode { get; init; } = HotkeyTriggerKey.RightAltVirtualKey;
    public string? PreferredMicrophoneId { get; init; }
    public bool LaunchAtStartup { get; init; }
    public bool DisableThinking { get; init; } = true;
    public bool RestoreClipboardAfterPaste { get; init; } = true;
    public bool GistSyncEnabled { get; init; } = true;
    public string? GistId { get; init; }
    public string? GistLastETag { get; init; }
    public DateTimeOffset? GistLastSyncedAtUtc { get; init; }
    public int GistSyncIntervalSeconds { get; init; } = 300;

    public HotkeyTriggerKey ResolveHotkeyTriggerKey() => TriggerKey switch
    {
        TriggerKeyPreset.RightCtrl => HotkeyTriggerKey.RightCtrl,
        TriggerKeyPreset.Custom
            when CustomTriggerVkCode > 0
            && CustomTriggerVkCode is not HotkeyTriggerKey.LeftAltVirtualKey
            and not HotkeyTriggerKey.LeftCtrlVirtualKey => HotkeyTriggerKey.Custom(CustomTriggerVkCode),
        _ => HotkeyTriggerKey.RightAlt,
    };
}

public interface IAppSettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public sealed class JsonAppSettingsStore : IAppSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public JsonAppSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = filePath;
    }

    public string FilePath { get; }

    public AppSettings Load()
    {
        if (!File.Exists(FilePath))
        {
            return new AppSettings();
        }

        try
        {
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            AppSettings? deserialized = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (deserialized is null)
            {
                return new AppSettings();
            }

            string normalizedModel = string.IsNullOrWhiteSpace(deserialized.Model)
                ? GeminiModelPresets.DefaultModel
                : deserialized.Model.Trim();
            string? normalizedGistId = string.IsNullOrWhiteSpace(deserialized.GistId)
                ? null
                : deserialized.GistId.Trim();
            int normalizedInterval = deserialized.GistSyncIntervalSeconds > 0
                ? deserialized.GistSyncIntervalSeconds
                : 300;

            return deserialized with
            {
                Model = normalizedModel,
                GistId = normalizedGistId,
                GistSyncIntervalSeconds = normalizedInterval,
            };
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
        catch (IOException)
        {
            return new AppSettings();
        }
        catch (UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = FilePath + ".tmp";
        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, FilePath, overwrite: true);
    }
}

public static class DictionaryAliasParser
{
    private static readonly char[] Separators = [',', '\uFF0C', '\u3001'];

    public static IReadOnlyList<string> ParseAliases(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return Array.Empty<string>();
        }

        string[] parts = rawInput.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        List<string> results = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                results.Add(trimmed);
            }
        }

        return results;
    }
}

public interface IDataProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

public interface IApiKeyStore : IApiKeyProvider
{
    Task SaveApiKeyAsync(string apiKey, CancellationToken cancellationToken = default);
    Task DeleteApiKeyAsync(CancellationToken cancellationToken = default);
    Task<bool> HasApiKeyAsync(CancellationToken cancellationToken = default);
}

public sealed class ProtectedFileApiKeyStore : IApiKeyStore
{
    private readonly IDataProtector _protector;

    public ProtectedFileApiKeyStore(string filePath, IDataProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        FilePath = filePath;
    }

    public string FilePath { get; }

    public async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        byte[] ciphertext = await File.ReadAllBytesAsync(FilePath, cancellationToken);
        if (ciphertext.Length == 0)
        {
            return null;
        }

        byte[] plaintext = _protector.Unprotect(ciphertext);
        string decoded = Encoding.UTF8.GetString(plaintext).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    public async Task SaveApiKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        string trimmed = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            await DeleteApiKeyAsync(cancellationToken);
            return;
        }

        string? parentDir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        byte[] plaintext = Encoding.UTF8.GetBytes(trimmed);
        byte[] ciphertext = _protector.Protect(plaintext);
        string tempPath = FilePath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, ciphertext, cancellationToken);
        File.Move(tempPath, FilePath, overwrite: true);
    }

    public Task DeleteApiKeyAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }

        return Task.CompletedTask;
    }

    public async Task<bool> HasApiKeyAsync(CancellationToken cancellationToken = default)
    {
        string? value = await GetApiKeyAsync(cancellationToken);
        return !string.IsNullOrWhiteSpace(value);
    }
}

public interface IGistTokenStore : IGistTokenProvider
{
    Task SaveGistTokenAsync(string token, CancellationToken cancellationToken = default);
    Task DeleteGistTokenAsync(CancellationToken cancellationToken = default);
    Task<bool> HasGistTokenAsync(CancellationToken cancellationToken = default);
}

public sealed class ProtectedFileGistTokenStore : IGistTokenStore
{
    private readonly ProtectedFileApiKeyStore _inner;

    public ProtectedFileGistTokenStore(string filePath, IDataProtector protector)
    {
        _inner = new ProtectedFileApiKeyStore(filePath, protector);
    }

    public string FilePath => _inner.FilePath;

    public Task<string?> GetGistTokenAsync(CancellationToken cancellationToken = default) =>
        _inner.GetApiKeyAsync(cancellationToken);

    public Task SaveGistTokenAsync(string token, CancellationToken cancellationToken = default) =>
        _inner.SaveApiKeyAsync(token, cancellationToken);

    public Task DeleteGistTokenAsync(CancellationToken cancellationToken = default) =>
        _inner.DeleteApiKeyAsync(cancellationToken);

    public Task<bool> HasGistTokenAsync(CancellationToken cancellationToken = default) =>
        _inner.HasApiKeyAsync(cancellationToken);
}

public interface IStartupRegistrationService
{
    bool IsEnabled();
    void SetEnabled(bool enabled);
}

public sealed class ConnectivityChangedEventArgs : EventArgs
{
    public ConnectivityChangedEventArgs(NetworkConnectivity connectivity)
    {
        Connectivity = connectivity;
    }

    public NetworkConnectivity Connectivity { get; }
}

public interface INetworkMonitor : IDisposable
{
    event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;

    bool IsOnline { get; }

    void StartMonitoring();
    void StopMonitoring();
}
