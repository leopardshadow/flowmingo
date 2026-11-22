using Flowmingo.Core.Models;
using Flowmingo.Core.StateMachine;
using Flowmingo.WinKit.Hotkey;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class WinHotkeyHookProcessorTests
{
    [Fact]
    public void PureRightAltTap_TriggersPreRollStartAndStop_AndSuppressesMenuActivation()
    {
        var processor = new WinHotkeyHookProcessor();

        WinHotkeyHookDecision down1 = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 10.000));
        Assert.Equal(HotkeyAction.StartPreRoll, down1.Action);
        Assert.False(down1.SuppressMenuActivation);

        WinHotkeyHookDecision up1 = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 10.180));
        Assert.Equal(HotkeyAction.StartRecording, up1.Action);
        Assert.True(up1.SuppressMenuActivation);
        Assert.Equal(HotkeySessionMode.Recording, processor.Mode);

        // Injected benign 0xE8 key emitted to cancel menu-bar activation must be completely ignored.
        WinHotkeyHookDecision injected = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: WinHotkeyHookProcessor.BenignMenuSuppressionVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: false,
            IsInjected: true,
            TimestampSeconds: 10.181));
        Assert.Equal(HotkeyAction.None, injected.Action);
        Assert.False(injected.SuppressMenuActivation);
        Assert.False(injected.SwallowKeyEvent);

        // Second tap stops recording and also suppresses menu bar focus steal.
        WinHotkeyHookDecision down2 = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 14.000));
        Assert.Equal(HotkeyAction.None, down2.Action);

        WinHotkeyHookDecision up2 = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 14.120));
        Assert.Equal(HotkeyAction.StopRecording, up2.Action);
        Assert.True(up2.SuppressMenuActivation);
        Assert.Equal(HotkeySessionMode.Idle, processor.Mode);
    }

    [Fact]
    public void AltGrSyntheticLeftCtrlAndRightAlt_Within25Ms_DoesNotTriggerDictation()
    {
        var processor = new WinHotkeyHookProcessor();

        // European/International Windows keyboard layouts emit synthetic non-extended VK_LCONTROL
        // followed immediately (<= 25ms) by extended VK_RMENU when pressing AltGr.
        WinHotkeyHookDecision lctrlDown = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.LeftCtrlVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: false,
            IsInjected: false,
            TimestampSeconds: 20.000));
        Assert.Equal(HotkeyAction.None, lctrlDown.Action);

        WinHotkeyHookDecision raltDown = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 20.010));
        Assert.Equal(HotkeyAction.None, raltDown.Action);
        Assert.False(raltDown.SuppressMenuActivation);

        WinHotkeyHookDecision lctrlUp = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.LeftCtrlVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: false,
            IsInjected: false,
            TimestampSeconds: 20.110));
        Assert.Equal(HotkeyAction.None, lctrlUp.Action);

        WinHotkeyHookDecision raltUp = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 20.115));
        Assert.Equal(HotkeyAction.None, raltUp.Action);
        Assert.False(raltUp.SuppressMenuActivation);
        Assert.Equal(HotkeySessionMode.Idle, processor.Mode);
    }

    [Fact]
    public void AltGrQuickReleaseWithin25MsBeforeRightAlt_StillFilteredAsAltGr()
    {
        var processor = new WinHotkeyHookProcessor();

        processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.LeftCtrlVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: false,
            IsInjected: false,
            TimestampSeconds: 30.000));
        processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.LeftCtrlVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: false,
            IsInjected: false,
            TimestampSeconds: 30.005));

        WinHotkeyHookDecision raltDown = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: true,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 30.020));
        Assert.Equal(HotkeyAction.None, raltDown.Action);

        WinHotkeyHookDecision raltUp = processor.Process(new WinKeyboardHookEvent(
            VirtualKeyCode: HotkeyTriggerKey.RightAltVirtualKey,
            IsKeyDown: false,
            IsExtendedKey: true,
            IsInjected: false,
            TimestampSeconds: 30.100));
        Assert.Equal(HotkeyAction.None, raltUp.Action);
        Assert.Equal(HotkeySessionMode.Idle, processor.Mode);
    }

    [Fact]
    public void RuntimeSwitchToRightCtrlAndCustomVk_WorksImmediately()
    {
        var processor = new WinHotkeyHookProcessor();

        processor.SetTriggerKey(HotkeyTriggerKey.RightCtrl);

        // Old Right Alt no longer triggers.
        Assert.Equal(HotkeyAction.None, processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.RightAltVirtualKey, true, true, false, 1.0)).Action);
        Assert.Equal(HotkeyAction.None, processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.RightAltVirtualKey, false, true, false, 1.1)).Action);

        // Right Ctrl triggers immediately without menu suppression.
        Assert.Equal(HotkeyAction.StartPreRoll, processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.RightCtrlVirtualKey, true, true, false, 2.0)).Action);
        WinHotkeyHookDecision startDecision = processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.RightCtrlVirtualKey, false, true, false, 2.15));
        Assert.Equal(HotkeyAction.StartRecording, startDecision.Action);
        Assert.False(startDecision.SuppressMenuActivation);

        // Switch mid-session to custom VK (F13 = 0x7C) and stop recording.
        const int f13Vk = 0x7C;
        processor.SetTriggerKey(HotkeyTriggerKey.Custom(f13Vk, "F13"));
        processor.Process(new WinKeyboardHookEvent(f13Vk, true, false, false, 5.0));
        WinHotkeyHookDecision stopDecision = processor.Process(new WinKeyboardHookEvent(f13Vk, false, false, false, 5.1));
        Assert.Equal(HotkeyAction.StopRecording, stopDecision.Action);
        Assert.False(stopDecision.SuppressMenuActivation);
        Assert.Equal(HotkeySessionMode.Idle, processor.Mode);
    }

    [Fact]
    public void EscapeKey_CancelsActiveRecordingAndSwallows_DoesNotSwallowWhenIdle()
    {
        var processor = new WinHotkeyHookProcessor();

        // Idle: Esc passes through untouched.
        WinHotkeyHookDecision idleEsc = processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.EscapeVirtualKey, true, false, false, 1.0));
        Assert.Equal(HotkeyAction.None, idleEsc.Action);
        Assert.False(idleEsc.SwallowKeyEvent);

        // Start recording via Right Alt tap.
        processor.Process(new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, false, 2.0));
        processor.Process(new WinKeyboardHookEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, false, 2.1));
        Assert.Equal(HotkeySessionMode.Recording, processor.Mode);

        // Recording: Esc cancels and swallows key event so active app doesn't close dialogs.
        WinHotkeyHookDecision activeEsc = processor.Process(new WinKeyboardHookEvent(
            HotkeyTriggerKey.EscapeVirtualKey, true, false, false, 3.0));
        Assert.Equal(HotkeyAction.CancelRecording, activeEsc.Action);
        Assert.True(activeEsc.SwallowKeyEvent);
        Assert.Equal(HotkeySessionMode.Idle, processor.Mode);
    }
}
