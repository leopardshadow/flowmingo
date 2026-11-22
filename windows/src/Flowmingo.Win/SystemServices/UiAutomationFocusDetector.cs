using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Flowmingo.Core.Coordinator;
using Flowmingo.WinKit.Delivery;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Inspects the active foreground window, checks process UIPI elevation via Win32 token queries,
/// and evaluates whether the focused UI Automation element accepts editable text input.
/// </summary>
public sealed class UiAutomationFocusDetector : IWinFocusDetector
{
    private const int ErrorAccessDenied = 5;

    public async Task<FocusContext> GetCurrentFocusAsync(CancellationToken cancellationToken = default)
    {
        WinFocusSnapshot snapshot = await GetFocusSnapshotAsync(cancellationToken);
        return new FocusContext(snapshot.IsTextInputFocused, snapshot.TargetAppId);
    }

    public Task<WinFocusSnapshot> GetFocusSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            nint hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == nint.Zero)
            {
                return new WinFocusSnapshot(
                    IsTextInputFocused: false,
                    TargetAppId: null,
                    ForegroundWindowHandle: nint.Zero,
                    ForegroundProcessId: 0,
                    IsTargetElevated: false);
            }

            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            string processName = GetProcessNameSafe(pid);
            bool isElevated = IsProcessElevated(pid);
            string targetAppId = string.Create(
                CultureInfo.InvariantCulture,
                $"{processName}:0x{hwnd:X}");

            bool isEditable = !isElevated && IsFocusedElementEditable();
            return new WinFocusSnapshot(
                IsTextInputFocused: isEditable,
                TargetAppId: targetAppId,
                ForegroundWindowHandle: hwnd,
                ForegroundProcessId: (int)pid,
                IsTargetElevated: isElevated);
        }, cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "UI Automation COM calls can fail or time out on restricted/transient windows; fail closed to Copy Popup.")]
    private static bool IsFocusedElementEditable()
    {
        try
        {
            AutomationElement? focused = AutomationElement.FocusedElement;
            if (focused is null)
            {
                return false;
            }

            AutomationElement.AutomationElementInformation current = focused.Current;
            if (!current.IsEnabled)
            {
                return false;
            }

            ControlType? controlType = current.ControlType;
            if (controlType == ControlType.Edit || controlType == ControlType.Document)
            {
                if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? valuePatternObj)
                    && valuePatternObj is ValuePattern valuePattern)
                {
                    return !valuePattern.Current.IsReadOnly;
                }

                return true;
            }

            if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? genericValueObj)
                && genericValueObj is ValuePattern genericValue)
            {
                return !genericValue.Current.IsReadOnly;
            }

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? textPatternObj)
                && textPatternObj is TextPattern)
            {
                return current.IsKeyboardFocusable;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Process name lookup is best-effort diagnostic metadata.")]
    private static string GetProcessNameSafe(uint pid)
    {
        if (pid == 0)
        {
            return "unknown";
        }

        try
        {
            using Process process = Process.GetProcessById((int)pid);
            return string.IsNullOrWhiteSpace(process.ProcessName) ? $"pid-{pid}" : process.ProcessName;
        }
        catch (Exception)
        {
            return $"pid-{pid}";
        }
    }

    private static bool IsProcessElevated(uint pid)
    {
        if (pid == 0)
        {
            return false;
        }

        nint processHandle = NativeMethods.OpenProcess(
            NativeMethods.ProcessQueryLimitedInformation,
            bInheritHandle: false,
            pid);

        if (processHandle == nint.Zero)
        {
            // Access denied when querying a foreground window from a standard process strongly indicates
            // a higher integrity / elevated target blocked by UIPI.
            return Marshal.GetLastWin32Error() == ErrorAccessDenied;
        }

        try
        {
            if (!NativeMethods.OpenProcessToken(processHandle, NativeMethods.TokenQuery, out nint tokenHandle))
            {
                return Marshal.GetLastWin32Error() == ErrorAccessDenied;
            }

            try
            {
                int structSize = Marshal.SizeOf<NativeMethods.TokenElevation>();
                bool ok = NativeMethods.GetTokenInformation(
                    tokenHandle,
                    NativeMethods.TokenElevationInfoClass,
                    out NativeMethods.TokenElevation elevation,
                    structSize,
                    out _);
                return ok && elevation.TokenIsElevated != 0;
            }
            finally
            {
                _ = NativeMethods.CloseHandle(tokenHandle);
            }
        }
        finally
        {
            _ = NativeMethods.CloseHandle(processHandle);
        }
    }
}
