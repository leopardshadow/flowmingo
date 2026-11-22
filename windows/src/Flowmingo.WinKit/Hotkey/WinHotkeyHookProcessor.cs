using Flowmingo.Core.Models;
using Flowmingo.Core.StateMachine;

namespace Flowmingo.WinKit.Hotkey;

public sealed record WinKeyboardHookEvent(
    int VirtualKeyCode,
    bool IsKeyDown,
    bool IsExtendedKey,
    bool IsInjected,
    double TimestampSeconds,
    bool HasOtherModifiersHeld = false);

public sealed record WinHotkeyHookDecision(
    HotkeyAction Action,
    bool SuppressMenuActivation,
    bool SwallowKeyEvent);

/// <summary>
/// Pure Windows WH_KEYBOARD_LL event processor wrapping <see cref="HotkeyStateMachine"/>.
/// Handles Right Alt menu-bar focus suppression signaling, AltGr synthetic VK_LCONTROL filtering,
/// runtime trigger key switching, and Esc active-only cancellation swallowing.
/// </summary>
public sealed class WinHotkeyHookProcessor
{
    public const int BenignMenuSuppressionVirtualKey = 0xE8;
    public const double DefaultAltGrPairingWindowSeconds = 0.025;

    private readonly object _gate = new();
    private readonly HotkeyStateMachine _stateMachine;
    private bool _leftCtrlHeld;
    private double? _lastLeftCtrlDownTimestamp;
    private bool _lastLeftCtrlWasNonExtended;

    public WinHotkeyHookProcessor(
        HotkeyTriggerKey? triggerKey = null,
        double maxTapDurationSeconds = HotkeyStateMachine.DefaultMaxTapDurationSeconds,
        double altGrPairingWindowSeconds = DefaultAltGrPairingWindowSeconds)
    {
        HotkeyTriggerKey chosen = triggerKey ?? HotkeyTriggerKey.RightAlt;
        _stateMachine = new HotkeyStateMachine(
            chosen,
            maxTapDurationSeconds,
            HotkeySessionMode.Idle,
            altGrPairingWindowSeconds);
        MaxTapDurationSeconds = maxTapDurationSeconds;
        AltGrPairingWindowSeconds = altGrPairingWindowSeconds;
    }

    public HotkeyTriggerKey TriggerKey
    {
        get
        {
            lock (_gate)
            {
                return _stateMachine.TriggerKey;
            }
        }
    }

    public double MaxTapDurationSeconds { get; }
    public double AltGrPairingWindowSeconds { get; }

    public HotkeySessionMode Mode
    {
        get
        {
            lock (_gate)
            {
                return _stateMachine.Mode;
            }
        }
    }

    public void SetTriggerKey(HotkeyTriggerKey triggerKey)
    {
        lock (_gate)
        {
            _stateMachine.SetTriggerKey(triggerKey);
        }
    }

    public void SyncMode(HotkeySessionMode mode)
    {
        lock (_gate)
        {
            _stateMachine.SetMode(mode);
        }
    }

    public WinHotkeyHookDecision Process(WinKeyboardHookEvent hookEvent)
    {
        ArgumentNullException.ThrowIfNull(hookEvent);

        if (hookEvent.IsInjected)
        {
            return new WinHotkeyHookDecision(
                HotkeyAction.None,
                SuppressMenuActivation: false,
                SwallowKeyEvent: false);
        }

        lock (_gate)
        {
            if (hookEvent.VirtualKeyCode == HotkeyTriggerKey.LeftCtrlVirtualKey)
            {
                _leftCtrlHeld = hookEvent.IsKeyDown;
                if (hookEvent.IsKeyDown)
                {
                    _lastLeftCtrlDownTimestamp = hookEvent.TimestampSeconds;
                    _lastLeftCtrlWasNonExtended = !hookEvent.IsExtendedKey;
                }
            }

            bool isAltGrSynthetic = false;
            if (hookEvent.VirtualKeyCode == HotkeyTriggerKey.RightAltVirtualKey)
            {
                if (_leftCtrlHeld)
                {
                    isAltGrSynthetic = true;
                }
                else if (_lastLeftCtrlDownTimestamp.HasValue && _lastLeftCtrlWasNonExtended)
                {
                    double delta = hookEvent.TimestampSeconds - _lastLeftCtrlDownTimestamp.Value;
                    if (delta >= 0.0 && delta <= AltGrPairingWindowSeconds + 1e-6)
                    {
                        isAltGrSynthetic = true;
                    }
                }
            }

            var coreEvent = new HotkeyKeyEvent(
                VirtualKeyCode: hookEvent.VirtualKeyCode,
                IsKeyDown: hookEvent.IsKeyDown,
                IsModifier: IsModifierVirtualKey(hookEvent.VirtualKeyCode),
                TimestampSeconds: hookEvent.TimestampSeconds,
                HasOtherModifiersHeld: hookEvent.HasOtherModifiersHeld,
                IsAltGrSynthetic: isAltGrSynthetic);

            HotkeyAction action = _stateMachine.Handle(coreEvent);

            bool isAltTrigger = _stateMachine.TriggerKey.VirtualKeyCode
                is HotkeyTriggerKey.RightAltVirtualKey or HotkeyTriggerKey.LeftAltVirtualKey;
            bool suppressMenuActivation = isAltTrigger
                && action is HotkeyAction.StartRecording or HotkeyAction.StopRecording;
            bool swallowKeyEvent = action == HotkeyAction.CancelRecording;

            return new WinHotkeyHookDecision(action, suppressMenuActivation, swallowKeyEvent);
        }
    }

    private static bool IsModifierVirtualKey(int vkCode) => vkCode is
        0x10 or 0x11 or 0x12 or // Shift, Control, Menu
        0xA0 or 0xA1 or         // Left/Right Shift
        0xA2 or 0xA3 or         // Left/Right Control
        0xA4 or 0xA5 or         // Left/Right Alt
        0x5B or 0x5C;           // Left/Right Windows
}
