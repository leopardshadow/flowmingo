using Flowmingo.Core.Models;
using Flowmingo.Core.StateMachine;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class HotkeyStateMachineTests
{
    [Fact]
    public void DefaultTriggerKey_IsRightAlt_AndTapTogglesIdleToRecordingAndBack()
    {
        var machine = new HotkeyStateMachine();
        Assert.Equal(HotkeyTriggerKey.RightAlt, machine.TriggerKey);
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);

        // Down starts pre-roll.
        HotkeyAction downAction = machine.Handle(new HotkeyKeyEvent(
            HotkeyTriggerKey.RightAltVirtualKey, IsKeyDown: true, IsModifier: true, TimestampSeconds: 10.0));
        Assert.Equal(HotkeyAction.StartPreRoll, downAction);

        // Key repeat while held is ignored.
        HotkeyAction repeatAction = machine.Handle(new HotkeyKeyEvent(
            HotkeyTriggerKey.RightAltVirtualKey, IsKeyDown: true, IsModifier: true, TimestampSeconds: 10.1));
        Assert.Equal(HotkeyAction.None, repeatAction);

        // Up within 0.45s starts recording.
        HotkeyAction upAction = machine.Handle(new HotkeyKeyEvent(
            HotkeyTriggerKey.RightAltVirtualKey, IsKeyDown: false, IsModifier: true, TimestampSeconds: 10.25));
        Assert.Equal(HotkeyAction.StartRecording, upAction);
        Assert.Equal(HotkeySessionMode.Recording, machine.Mode);

        // Second tap stops recording.
        Assert.Equal(
            HotkeyAction.None,
            machine.Handle(new HotkeyKeyEvent(
                HotkeyTriggerKey.RightAltVirtualKey, IsKeyDown: true, IsModifier: true, TimestampSeconds: 15.0)));
        Assert.Equal(
            HotkeyAction.StopRecording,
            machine.Handle(new HotkeyKeyEvent(
                HotkeyTriggerKey.RightAltVirtualKey, IsKeyDown: false, IsModifier: true, TimestampSeconds: 15.45)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);
    }

    [Fact]
    public void LeftAltAndLeftCtrl_NeverTriggerDictation()
    {
        var rightAltMachine = new HotkeyStateMachine(HotkeyTriggerKey.RightAlt);
        Assert.Equal(HotkeyAction.None, rightAltMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftAltVirtualKey, true, true, 1.0)));
        Assert.Equal(HotkeyAction.None, rightAltMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftAltVirtualKey, false, true, 1.1)));
        Assert.Equal(HotkeyAction.None, rightAltMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, true, true, 2.0)));
        Assert.Equal(HotkeyAction.None, rightAltMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, false, true, 2.1)));
        Assert.Equal(HotkeySessionMode.Idle, rightAltMachine.Mode);

        var rightCtrlMachine = new HotkeyStateMachine(HotkeyTriggerKey.RightCtrl);
        Assert.Equal(HotkeyAction.None, rightCtrlMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, true, true, 1.0)));
        Assert.Equal(HotkeyAction.None, rightCtrlMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, false, true, 1.1)));
        Assert.Equal(HotkeyAction.None, rightCtrlMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftAltVirtualKey, true, true, 2.0)));
        Assert.Equal(HotkeyAction.None, rightCtrlMachine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftAltVirtualKey, false, true, 2.1)));
        Assert.Equal(HotkeySessionMode.Idle, rightCtrlMachine.Mode);
    }

    [Fact]
    public void ConfigurableTriggerKey_SupportsRightCtrlAndCustomVirtualKey()
    {
        var machine = new HotkeyStateMachine(HotkeyTriggerKey.RightCtrl);
        Assert.Equal(HotkeyAction.StartPreRoll, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightCtrlVirtualKey, true, true, 1.0)));
        Assert.Equal(HotkeyAction.StartRecording, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightCtrlVirtualKey, false, true, 1.2)));
        Assert.Equal(HotkeySessionMode.Recording, machine.Mode);

        // Switch to custom trigger key (e.g., F13 = 0x7C) while idle.
        machine.SetMode(HotkeySessionMode.Idle);
        machine.SetTriggerKey(HotkeyTriggerKey.Custom(0x7C, "F13"));
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightCtrlVirtualKey, true, true, 2.0)));
        Assert.Equal(HotkeyAction.StartPreRoll, machine.Handle(new HotkeyKeyEvent(0x7C, true, false, 3.0)));
        Assert.Equal(HotkeyAction.StartRecording, machine.Handle(new HotkeyKeyEvent(0x7C, false, false, 3.1)));
        Assert.Equal(HotkeySessionMode.Recording, machine.Mode);
    }

    [Fact]
    public void HoldLongerThanThreshold_DiscardsPreRollAndDoesNotToggle()
    {
        var machine = new HotkeyStateMachine();
        Assert.Equal(HotkeyAction.StartPreRoll, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 10.0)));
        Assert.Equal(HotkeyAction.DiscardPreRoll, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 10.46)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);
    }

    [Fact]
    public void ComboKeyPressedWhileTriggerHeld_DiscardsPreRollAndDoesNotToggle()
    {
        var machine = new HotkeyStateMachine();
        Assert.Equal(HotkeyAction.StartPreRoll, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 10.0)));
        // Press 'A' (0x41) while Right Alt is held.
        Assert.Equal(HotkeyAction.DiscardPreRoll, machine.Handle(new HotkeyKeyEvent(0x41, true, false, 10.1)));
        // Releasing Right Alt within 0.45s still must not toggle.
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 10.2)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);
    }

    [Fact]
    public void AltGrProtection_SyntheticLeftCtrlPlusRightAltDoesNotTrigger()
    {
        var machine = new HotkeyStateMachine(HotkeyTriggerKey.RightAlt);

        // Case 1: Windows AltGr sends synthetic VK_LCONTROL down immediately before VK_RMENU down.
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, true, true, 20.000)));
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 20.002)));
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.LeftCtrlVirtualKey, false, true, 20.100)));
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 20.102)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);

        // Case 2: Explicitly marked as AltGr synthetic event.
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(
            HotkeyTriggerKey.RightAltVirtualKey, true, true, 30.0, IsAltGrSynthetic: true)));
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(
            HotkeyTriggerKey.RightAltVirtualKey, false, true, 30.1, IsAltGrSynthetic: true)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);

        // Case 3: Normal standalone Right Alt tap well after Left Ctrl release still works.
        Assert.Equal(HotkeyAction.StartPreRoll, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, true, true, 35.0)));
        Assert.Equal(HotkeyAction.StartRecording, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.RightAltVirtualKey, false, true, 35.15)));
        Assert.Equal(HotkeySessionMode.Recording, machine.Mode);
    }

    [Fact]
    public void EscapeKey_CancelsWhenRecordingAndDoesNothingWhenIdle()
    {
        var machine = new HotkeyStateMachine();
        Assert.Equal(HotkeyAction.None, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.EscapeVirtualKey, true, false, 1.0)));

        machine.SetMode(HotkeySessionMode.Recording);
        Assert.Equal(HotkeyAction.CancelRecording, machine.Handle(new HotkeyKeyEvent(HotkeyTriggerKey.EscapeVirtualKey, true, false, 2.0)));
        Assert.Equal(HotkeySessionMode.Idle, machine.Mode);
    }
}
