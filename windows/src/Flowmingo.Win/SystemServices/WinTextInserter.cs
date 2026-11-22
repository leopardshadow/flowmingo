using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Flowmingo.WinKit.Delivery;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// WPF STA-thread clipboard adapter backing up, writing, and clearing Windows clipboard text.
/// </summary>
public sealed class WpfClipboardAdapter : IClipboardAdapter
{
    private readonly Dispatcher _dispatcher;

    public WpfClipboardAdapter(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return InvokeStaAsync(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
    }

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return InvokeStaAsync(() =>
        {
            Clipboard.SetText(text ?? string.Empty);
            return true;
        });
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return InvokeStaAsync(() =>
        {
            Clipboard.Clear();
            return true;
        });
    }

    private Task<T> InvokeStaAsync<T>(Func<T> action)
    {
        if (_dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return _dispatcher.InvokeAsync(action).Task;
    }
}

/// <summary>
/// Sends synthetic Ctrl+V via Win32 SendInput.
/// </summary>
public sealed class WinSendInputSimulator : IInputSimulator
{
    public Task SendCtrlVAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        NativeMethods.InputUnionRecord[] inputs =
        [
            CreateKeyInput(NativeMethods.VkControl, keyUp: false),
            CreateKeyInput(NativeMethods.VkV, keyUp: false),
            CreateKeyInput(NativeMethods.VkV, keyUp: true),
            CreateKeyInput(NativeMethods.VkControl, keyUp: true),
        ];

        uint sent = NativeMethods.SendInput(
            (uint)inputs.Length,
            inputs,
            Marshal.SizeOf<NativeMethods.InputUnionRecord>());

        if (sent != inputs.Length)
        {
            throw new UipiBlockedException(
                $"SendInput delivered {sent}/{inputs.Length} events (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        return Task.CompletedTask;
    }

    private static NativeMethods.InputUnionRecord CreateKeyInput(ushort vk, bool keyUp) =>
        new()
        {
            Type = NativeMethods.InputKeyboard,
            Data = new NativeMethods.InputDataUnion
            {
                Keyboard = new NativeMethods.KeyboardInputRecord
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Flags = keyUp ? NativeMethods.KeyEventFKeyUp : 0,
                },
            },
        };
}

public static class WinTextInserterFactory
{
    public static TransientClipboardPaster Create(
        Dispatcher dispatcher,
        IWinFocusDetector focusDetector,
        bool restoreClipboard = true)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(focusDetector);

        return new TransientClipboardPaster(
            clipboard: new WpfClipboardAdapter(dispatcher),
            inputSimulator: new WinSendInputSimulator(),
            focusSnapshotProvider: focusDetector.GetFocusSnapshotAsync,
            restoreClipboard: restoreClipboard,
            restoreDelay: TimeSpan.FromMilliseconds(120));
    }
}
