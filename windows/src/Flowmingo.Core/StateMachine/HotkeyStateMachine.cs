using Flowmingo.Core.Models;

namespace Flowmingo.Core.StateMachine;

public enum HotkeySessionMode
{
    Idle,
    Recording,
}

public enum HotkeyAction
{
    None,
    StartPreRoll,
    DiscardPreRoll,
    StartRecording,
    StopRecording,
    CancelRecording,
}

public sealed record HotkeyKeyEvent(
    int VirtualKeyCode,
    bool IsKeyDown,
    bool IsModifier,
    double TimestampSeconds,
    bool HasOtherModifiersHeld = false,
    bool IsAltGrSynthetic = false);

/// <summary>
/// Pure tap-to-toggle hotkey state machine supporting configurable trigger key (default Right Alt),
/// Left Alt/Ctrl immunity, combo rejection, AltGr synthetic LeftCtrl+RightAlt protection, and Esc cancellation.
/// </summary>
public sealed class HotkeyStateMachine
{
    public const double DefaultMaxTapDurationSeconds = 0.45;
    public const double DefaultAltGrWindowSeconds = 0.05;

    private double? _triggerPressTimestamp;
    private bool _comboDetected;
    private bool _preRollActive;
    private bool _leftCtrlHeld;
    private double? _lastLeftCtrlDownTimestamp;

    public HotkeyStateMachine(
        HotkeyTriggerKey? triggerKey = null,
        double maxTapDurationSeconds = DefaultMaxTapDurationSeconds,
        HotkeySessionMode initialMode = HotkeySessionMode.Idle,
        double altGrWindowSeconds = DefaultAltGrWindowSeconds)
    {
        HotkeyTriggerKey chosen = triggerKey ?? HotkeyTriggerKey.RightAlt;
        ValidateTriggerKey(chosen);
        TriggerKey = chosen;
        MaxTapDurationSeconds = maxTapDurationSeconds;
        Mode = initialMode;
        AltGrWindowSeconds = altGrWindowSeconds;
    }

    public HotkeyTriggerKey TriggerKey { get; private set; }
    public double MaxTapDurationSeconds { get; }
    public double AltGrWindowSeconds { get; }
    public HotkeySessionMode Mode { get; private set; }

    public void SetTriggerKey(HotkeyTriggerKey triggerKey)
    {
        ValidateTriggerKey(triggerKey);
        TriggerKey = triggerKey;
        ResetPendingTrigger();
    }

    public void SetMode(HotkeySessionMode mode)
    {
        Mode = mode;
        if (mode == HotkeySessionMode.Idle)
        {
            ResetPendingTrigger();
        }
    }

    public HotkeyAction Handle(HotkeyKeyEvent keyEvent)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);

        // Track Left Ctrl state for AltGr synthetic LeftCtrl + RightAlt detection.
        if (keyEvent.VirtualKeyCode == HotkeyTriggerKey.LeftCtrlVirtualKey)
        {
            _leftCtrlHeld = keyEvent.IsKeyDown;
            if (keyEvent.IsKeyDown)
            {
                _lastLeftCtrlDownTimestamp = keyEvent.TimestampSeconds;
            }
        }

        // Left Alt and Left Ctrl must never act as dictation trigger keys.
        if (keyEvent.VirtualKeyCode is HotkeyTriggerKey.LeftAltVirtualKey or HotkeyTriggerKey.LeftCtrlVirtualKey)
        {
            return HandleNonTriggerEvent(keyEvent);
        }

        if (keyEvent.VirtualKeyCode == TriggerKey.VirtualKeyCode)
        {
            return keyEvent.IsKeyDown
                ? HandleTriggerDown(keyEvent)
                : HandleTriggerUp(keyEvent);
        }

        return HandleNonTriggerEvent(keyEvent);
    }

    private HotkeyAction HandleTriggerDown(HotkeyKeyEvent keyEvent)
    {
        // Ignore auto-repeat KeyDown while trigger is already held.
        if (_triggerPressTimestamp.HasValue)
        {
            return HotkeyAction.None;
        }

        bool isAltGr = IsAltGrEvent(keyEvent);
        if (isAltGr || keyEvent.HasOtherModifiersHeld)
        {
            _triggerPressTimestamp = keyEvent.TimestampSeconds;
            _comboDetected = true;
            _preRollActive = false;
            return HotkeyAction.None;
        }

        _triggerPressTimestamp = keyEvent.TimestampSeconds;
        _comboDetected = false;
        if (Mode == HotkeySessionMode.Idle)
        {
            _preRollActive = true;
            return HotkeyAction.StartPreRoll;
        }

        return HotkeyAction.None;
    }

    private HotkeyAction HandleTriggerUp(HotkeyKeyEvent keyEvent)
    {
        if (!_triggerPressTimestamp.HasValue)
        {
            return HotkeyAction.None;
        }

        double pressTimestamp = _triggerPressTimestamp.Value;
        _triggerPressTimestamp = null;

        double holdDuration = keyEvent.TimestampSeconds - pressTimestamp;
        bool wasCombo = _comboDetected || keyEvent.IsAltGrSynthetic;
        bool hadPreRoll = _preRollActive;
        _comboDetected = false;
        _preRollActive = false;

        // Small floating-point tolerance around exact boundary (e.g., 0.45s).
        bool isValidTap = !wasCombo
            && holdDuration >= 0.0
            && holdDuration <= (MaxTapDurationSeconds + 1e-6);

        if (!isValidTap)
        {
            return hadPreRoll ? HotkeyAction.DiscardPreRoll : HotkeyAction.None;
        }

        if (Mode == HotkeySessionMode.Idle)
        {
            Mode = HotkeySessionMode.Recording;
            return HotkeyAction.StartRecording;
        }

        Mode = HotkeySessionMode.Idle;
        return HotkeyAction.StopRecording;
    }

    private HotkeyAction HandleNonTriggerEvent(HotkeyKeyEvent keyEvent)
    {
        if (_triggerPressTimestamp.HasValue)
        {
            if (keyEvent.IsKeyDown || keyEvent.IsModifier)
            {
                _comboDetected = true;
                if (_preRollActive)
                {
                    _preRollActive = false;
                    return HotkeyAction.DiscardPreRoll;
                }
            }

            return HotkeyAction.None;
        }

        if (keyEvent.IsKeyDown
            && keyEvent.VirtualKeyCode == HotkeyTriggerKey.EscapeVirtualKey
            && Mode == HotkeySessionMode.Recording)
        {
            Mode = HotkeySessionMode.Idle;
            return HotkeyAction.CancelRecording;
        }

        return HotkeyAction.None;
    }

    private bool IsAltGrEvent(HotkeyKeyEvent keyEvent)
    {
        if (keyEvent.IsAltGrSynthetic)
        {
            return true;
        }

        if (TriggerKey.VirtualKeyCode != HotkeyTriggerKey.RightAltVirtualKey)
        {
            return false;
        }

        if (_leftCtrlHeld)
        {
            return true;
        }

        if (_lastLeftCtrlDownTimestamp.HasValue)
        {
            double delta = keyEvent.TimestampSeconds - _lastLeftCtrlDownTimestamp.Value;
            if (delta >= 0.0 && delta <= AltGrWindowSeconds + 1e-6)
            {
                return true;
            }
        }

        return false;
    }

    private void ResetPendingTrigger()
    {
        _triggerPressTimestamp = null;
        _comboDetected = false;
        _preRollActive = false;
    }

    private static void ValidateTriggerKey(HotkeyTriggerKey triggerKey)
    {
        if (triggerKey.VirtualKeyCode is HotkeyTriggerKey.LeftAltVirtualKey or HotkeyTriggerKey.LeftCtrlVirtualKey)
        {
            throw new ArgumentException("Left Alt and Left Ctrl cannot be configured as dictation trigger keys.", nameof(triggerKey));
        }
    }
}
