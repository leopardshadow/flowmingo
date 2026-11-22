using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Flowmingo.Core.Models;
using Flowmingo.Core.StateMachine;
using Flowmingo.WinKit.Hotkey;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Installs a Windows WH_KEYBOARD_LL hook, delegates event classification to <see cref="WinHotkeyHookProcessor"/>,
/// suppresses Windows menu-bar activation on bare Right Alt release by swallowing the raw release and atomically
/// injecting [0xE8 DOWN, 0xE8 UP, VK_RMENU UP], and keeps the callback delegate rooted for the entire hook lifetime.
/// </summary>
public sealed class WinHotkeyManager : IDisposable
{
    private readonly WinHotkeyHookProcessor _processor;
    private readonly Func<HotkeyAction, Task> _onAction;
    private readonly NativeMethods.LowLevelKeyboardProc _hookCallback;
    private nint _hookHandle;
    private bool _disposed;

    public WinHotkeyManager(
        WinHotkeyHookProcessor processor,
        Func<HotkeyAction, Task> onAction)
    {
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        _onAction = onAction ?? throw new ArgumentNullException(nameof(onAction));
        // Root the delegate instance on this object so GC cannot relocate/collect it while native hook is active.
        _hookCallback = HookCallback;
    }

    public bool IsActive => _hookHandle != nint.Zero;

    public bool Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hookHandle != nint.Zero)
        {
            return true;
        }

        // GetModuleHandle(null) is single-file safe and avoids Process.MainModule permission edge cases.
        nint moduleHandle = NativeMethods.GetModuleHandle(null);
        nint fnPtr = Marshal.GetFunctionPointerForDelegate(_hookCallback);
        _hookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, fnPtr, moduleHandle, 0);
        return _hookHandle != nint.Zero;
    }

    public void StopHook()
    {
        if (_hookHandle != nint.Zero)
        {
            _ = NativeMethods.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = nint.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopHook();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Low-level Windows keyboard hook callback must never throw managed exceptions across native boundary.")]
    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero)
        {
            int message = (int)wParam;
            bool isKeyDown = message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
            bool isKeyUp = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;

            if (isKeyDown || isKeyUp)
            {
                try
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KeyboardLowLevelHookStruct>(lParam);
                    bool isExtended = (info.Flags & NativeMethods.LlkhfExtended) != 0;
                    bool isInjected = (info.Flags & NativeMethods.LlkhfInjected) != 0;
                    double timestampSeconds = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
                    bool hasOtherModifiersHeld = AreOtherNonTriggerModifiersHeld((int)info.VkCode);

                    var hookEvent = new WinKeyboardHookEvent(
                        VirtualKeyCode: (int)info.VkCode,
                        IsKeyDown: isKeyDown,
                        IsExtendedKey: isExtended,
                        IsInjected: isInjected,
                        TimestampSeconds: timestampSeconds,
                        HasOtherModifiersHeld: hasOtherModifiersHeld);

                    WinHotkeyHookDecision decision = _processor.Process(hookEvent);

                    if (decision.Action != HotkeyAction.None)
                    {
                        HotkeyAction actionToRun = decision.Action;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _onAction(actionToRun);
                            }
                            catch (Exception)
                            {
                                // Action handler reports errors via controller status / tray feedback.
                            }
                        });
                    }

                    if (decision.SuppressMenuActivation)
                    {
                        // Swallow the original VK_RMENU UP and emit [0xE8 DOWN, 0xE8 UP, VK_RMENU UP]
                        // in a single SendInput batch so 0xE8 is strictly ordered BEFORE Alt release
                        // (preventing Windows from activating the foreground window's menu bar).
                        InjectMenuSuppressionAndRelease((ushort)info.VkCode, isExtended);
                        return 1;
                    }

                    if (decision.SwallowKeyEvent)
                    {
                        return 1;
                    }
                }
                catch (Exception)
                {
                    // Never allow exceptions to unwind through WH_KEYBOARD_LL.
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private static bool AreOtherNonTriggerModifiersHeld(int currentVk)
    {
        bool shiftHeld = (NativeMethods.GetAsyncKeyState(NativeMethods.VkShift) & 0x8000) != 0;
        bool leftWinHeld = (NativeMethods.GetAsyncKeyState(NativeMethods.VkLeftWin) & 0x8000) != 0;
        bool rightWinHeld = (NativeMethods.GetAsyncKeyState(NativeMethods.VkRightWin) & 0x8000) != 0;
        bool leftAltHeld = currentVk != HotkeyTriggerKey.LeftAltVirtualKey
            && (NativeMethods.GetAsyncKeyState(HotkeyTriggerKey.LeftAltVirtualKey) & 0x8000) != 0;
        bool rightAltHeld = currentVk != HotkeyTriggerKey.RightAltVirtualKey
            && (NativeMethods.GetAsyncKeyState(HotkeyTriggerKey.RightAltVirtualKey) & 0x8000) != 0;
        bool leftCtrlHeld = currentVk != HotkeyTriggerKey.LeftCtrlVirtualKey
            && (NativeMethods.GetAsyncKeyState(HotkeyTriggerKey.LeftCtrlVirtualKey) & 0x8000) != 0;
        bool rightCtrlHeld = currentVk != HotkeyTriggerKey.RightCtrlVirtualKey
            && (NativeMethods.GetAsyncKeyState(HotkeyTriggerKey.RightCtrlVirtualKey) & 0x8000) != 0;

        return shiftHeld
            || leftWinHeld
            || rightWinHeld
            || leftAltHeld
            || rightAltHeld
            || leftCtrlHeld
            || rightCtrlHeld;
    }

    private static void InjectMenuSuppressionAndRelease(ushort releaseVk, bool isExtended)
    {
        uint releaseFlags = NativeMethods.KeyEventFKeyUp
            | (isExtended ? NativeMethods.KeyEventFExtendedKey : 0u);

        NativeMethods.InputUnionRecord[] inputs =
        [
            CreateKeyInput(WinHotkeyHookProcessor.BenignMenuSuppressionVirtualKey, flags: 0),
            CreateKeyInput(WinHotkeyHookProcessor.BenignMenuSuppressionVirtualKey, flags: NativeMethods.KeyEventFKeyUp),
            CreateKeyInput(releaseVk, flags: releaseFlags),
        ];

        _ = NativeMethods.SendInput(
            (uint)inputs.Length,
            inputs,
            Marshal.SizeOf<NativeMethods.InputUnionRecord>());
    }

    private static NativeMethods.InputUnionRecord CreateKeyInput(ushort vk, uint flags) =>
        new()
        {
            Type = NativeMethods.InputKeyboard,
            Data = new NativeMethods.InputDataUnion
            {
                Keyboard = new NativeMethods.KeyboardInputRecord
                {
                    VirtualKey = vk,
                    ScanCode = 0,
                    Flags = flags,
                },
            },
        };
}
