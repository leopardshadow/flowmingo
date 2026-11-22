using System.Diagnostics.CodeAnalysis;
using Flowmingo.WinKit.Settings;
using Microsoft.Win32;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Manages launch-at-startup registration in HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "Flowmingo";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Registry read failure on restricted systems should report disabled gracefully.")]
    public bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            string? value = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Registry write failure on locked-down enterprise endpoints should not crash settings save.")]
    public void SetEnabled(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);

            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception)
        {
            // Ignore registry permission errors gracefully.
        }
    }
}
