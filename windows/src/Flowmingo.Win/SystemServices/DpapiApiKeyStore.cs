using System.IO;
using System.Security.Cryptography;
using Flowmingo.WinKit.Settings;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Encrypts and decrypts secrets using Windows DPAPI scoped to the current Windows user account.
/// </summary>
public sealed class DpapiDataProtector : IDataProtector
{
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return ProtectedData.Protect(plaintext, optionalEntropy: null, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        return ProtectedData.Unprotect(ciphertext, optionalEntropy: null, DataProtectionScope.CurrentUser);
    }
}

public static class DpapiApiKeyStoreFactory
{
    public static ProtectedFileApiKeyStore Create(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        string keyFilePath = Path.Combine(appDataDirectory, "gemini.key.dpapi");
        return new ProtectedFileApiKeyStore(keyFilePath, new DpapiDataProtector());
    }
}

public static class DpapiGistTokenStoreFactory
{
    public static ProtectedFileGistTokenStore Create(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        string tokenFilePath = Path.Combine(appDataDirectory, "github-gist-token.dpapi");
        return new ProtectedFileGistTokenStore(tokenFilePath, new DpapiDataProtector());
    }
}
