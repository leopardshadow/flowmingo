using Flowmingo.Core.Models;
using Flowmingo.WinKit.Delivery;
using Xunit;

namespace Flowmingo.Win.Tests;

public sealed class FocusAndClipboardDeliveryE2ETests
{
    [Fact]
    public async Task EditableSameWindowNonElevated_BacksUpClipboard_Pastes_AndRestoresOriginal()
    {
        var clipboard = new FakeClipboardAdapter { CurrentText = "original-clipboard-value" };
        var simulator = new FakeInputSimulator(clipboard);
        var focusSnapshot = new WinFocusSnapshot(
            IsTextInputFocused: true,
            TargetAppId: "code.exe:0x2000",
            ForegroundWindowHandle: 0x2000,
            ForegroundProcessId: 1234,
            IsTargetElevated: false);
        var focus = new FakeWinFocusDetector { CurrentSnapshot = focusSnapshot };
        var paster = new TransientClipboardPaster(
            clipboard,
            simulator,
            focus.GetFocusSnapshotAsync,
            restoreClipboard: true,
            restoreDelay: TimeSpan.Zero);
        var router = new SmartDeliveryRouter(focus, paster);

        var completed = new RecordingRecord
        {
            Status = RecordingStatus.Completed,
            RawTranscript = "嗯 你好世界",
            PolishedText = "你好，世界！",
        };

        DeliveryOutcome outcome = await router.DeliverAsync(completed, focusSnapshot, isBackgroundRetry: false);

        Assert.True(outcome.Pasted);
        Assert.Null(outcome.CopyPopup);
        Assert.Null(outcome.BackgroundNotification);
        Assert.Equal(1, simulator.CtrlVCount);
        Assert.Equal("你好，世界！", simulator.ClipboardAtCtrlV[0]);
        Assert.Equal("original-clipboard-value", clipboard.CurrentText);
        Assert.Equal(
            ["GET:original-clipboard-value", "SET:你好，世界！", "CTRL+V", "SET:original-clipboard-value"],
            clipboard.Operations);
    }

    [Fact]
    public async Task NonEditableFocus_DoesNotTouchClipboardOrSendCtrlV_TriggersCopyPopup()
    {
        var clipboard = new FakeClipboardAdapter { CurrentText = "keep-me" };
        var simulator = new FakeInputSimulator(clipboard);
        var initialFocus = new WinFocusSnapshot(false, "explorer.exe:0x3000", 0x3000, 300, false);
        var focus = new FakeWinFocusDetector { CurrentSnapshot = initialFocus };
        var paster = new TransientClipboardPaster(clipboard, simulator, focus.GetFocusSnapshotAsync, restoreDelay: TimeSpan.Zero);
        var router = new SmartDeliveryRouter(focus, paster);

        var completed = new RecordingRecord
        {
            Status = RecordingStatus.Completed,
            PolishedText = "這不該盲貼。",
        };

        DeliveryOutcome outcome = await router.DeliverAsync(completed, initialFocus, isBackgroundRetry: false);

        Assert.False(outcome.Pasted);
        Assert.NotNull(outcome.CopyPopup);
        Assert.Equal(CopyPopupReason.NoTextInputFocused, outcome.CopyPopup.Reason);
        Assert.Equal(0, simulator.CtrlVCount);
        Assert.Empty(clipboard.Operations);
        Assert.Equal("keep-me", clipboard.CurrentText);
    }

    [Fact]
    public async Task ForegroundWindowChangedDuringTranscription_TriggersCopyPopupWithoutBlindPaste()
    {
        var clipboard = new FakeClipboardAdapter { CurrentText = "untouched" };
        var simulator = new FakeInputSimulator(clipboard);
        var initialFocus = new WinFocusSnapshot(true, "notepad.exe:0x4000", 0x4000, 400, false);
        var changedFocus = new WinFocusSnapshot(true, "chrome.exe:0x5000", 0x5000, 500, false);
        var focus = new FakeWinFocusDetector { CurrentSnapshot = changedFocus };
        var paster = new TransientClipboardPaster(clipboard, simulator, focus.GetFocusSnapshotAsync, restoreDelay: TimeSpan.Zero);
        var router = new SmartDeliveryRouter(focus, paster);

        var completed = new RecordingRecord
        {
            Status = RecordingStatus.Completed,
            PolishedText = "不要貼錯視窗。",
        };

        DeliveryOutcome outcome = await router.DeliverAsync(completed, initialFocus, isBackgroundRetry: false);

        Assert.False(outcome.Pasted);
        Assert.NotNull(outcome.CopyPopup);
        Assert.Equal(CopyPopupReason.ForegroundWindowChanged, outcome.CopyPopup.Reason);
        Assert.Equal(0, simulator.CtrlVCount);
        Assert.Empty(clipboard.Operations);
    }

    [Fact]
    public async Task UipiElevatedTargetWindow_RefusesBlindSendInput_AndFallsBackToCopyPopup()
    {
        var clipboard = new FakeClipboardAdapter { CurrentText = "safe-clipboard" };
        var simulator = new FakeInputSimulator(clipboard);
        var elevatedFocus = new WinFocusSnapshot(true, "wt.exe:0x6000", 0x6000, 600, IsTargetElevated: true);
        var focus = new FakeWinFocusDetector { CurrentSnapshot = elevatedFocus };
        var paster = new TransientClipboardPaster(clipboard, simulator, focus.GetFocusSnapshotAsync, restoreDelay: TimeSpan.Zero);
        var router = new SmartDeliveryRouter(focus, paster);

        // Direct PasteAsync also throws UipiBlockedException without touching clipboard or SendInput.
        await Assert.ThrowsAsync<UipiBlockedException>(() => paster.InsertTextAsync("admin text"));
        Assert.Equal(0, simulator.CtrlVCount);
        Assert.Empty(clipboard.Operations);

        var completed = new RecordingRecord
        {
            Status = RecordingStatus.Completed,
            PolishedText = "管理員視窗安全降級。",
        };

        DeliveryOutcome outcome = await router.DeliverAsync(completed, elevatedFocus, isBackgroundRetry: false);

        Assert.False(outcome.Pasted);
        Assert.NotNull(outcome.CopyPopup);
        Assert.Equal(CopyPopupReason.TargetWindowElevated, outcome.CopyPopup.Reason);
        Assert.Equal(0, simulator.CtrlVCount);
        Assert.Empty(clipboard.Operations);
        Assert.Equal("safe-clipboard", clipboard.CurrentText);
    }

    [Fact]
    public async Task BackgroundRetryCompletion_EmitsBackgroundNotification_NeverAutoPastes()
    {
        var clipboard = new FakeClipboardAdapter { CurrentText = "do-not-clobber" };
        var simulator = new FakeInputSimulator(clipboard);
        var focusSnapshot = new WinFocusSnapshot(true, "notepad.exe:0x7000", 0x7000, 700, false);
        var focus = new FakeWinFocusDetector { CurrentSnapshot = focusSnapshot };
        var paster = new TransientClipboardPaster(clipboard, simulator, focus.GetFocusSnapshotAsync, restoreDelay: TimeSpan.Zero);
        var router = new SmartDeliveryRouter(focus, paster);

        var completed = new RecordingRecord
        {
            Status = RecordingStatus.Completed,
            PolishedText = "背景補轉錄結果。",
        };

        DeliveryOutcome outcome = await router.DeliverAsync(completed, focusSnapshot, isBackgroundRetry: true);

        Assert.False(outcome.Pasted);
        Assert.Null(outcome.CopyPopup);
        Assert.NotNull(outcome.BackgroundNotification);
        Assert.Equal(completed.Id, outcome.BackgroundNotification.Record.Id);
        Assert.Equal(0, simulator.CtrlVCount);
        Assert.Empty(clipboard.Operations);
    }
}
