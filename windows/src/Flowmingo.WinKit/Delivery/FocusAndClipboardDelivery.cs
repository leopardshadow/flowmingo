using System.Diagnostics.CodeAnalysis;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;

namespace Flowmingo.WinKit.Delivery;

public sealed record WinFocusSnapshot(
    bool IsTextInputFocused,
    string? TargetAppId,
    nint ForegroundWindowHandle,
    int ForegroundProcessId,
    bool IsTargetElevated);

public interface IWinFocusDetector : IFocusDetector
{
    Task<WinFocusSnapshot> GetFocusSnapshotAsync(CancellationToken cancellationToken = default);
}

public interface IClipboardAdapter
{
    Task<string?> GetTextAsync(CancellationToken cancellationToken = default);
    Task SetTextAsync(string text, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IInputSimulator
{
    Task SendCtrlVAsync(CancellationToken cancellationToken = default);
}

public sealed class UipiBlockedException : Exception
{
    public UipiBlockedException()
        : base("Target window is elevated and cannot receive synthetic input due to Windows UIPI.")
    {
    }

    public UipiBlockedException(string message)
        : base(message)
    {
    }

    public UipiBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public enum CopyPopupReason
{
    NoTextInputFocused,
    ForegroundWindowChanged,
    TargetWindowElevated,
    BackgroundRetryCompleted,
    PasteFailed,
}

public sealed record NoInputCopyState(
    RecordingRecord Record,
    CopyPopupReason Reason,
    string Title,
    string Subtitle);

public sealed record BackgroundRetryNotification(
    RecordingRecord Record,
    string Title,
    string Message);

public sealed record DeliveryOutcome(
    bool Pasted,
    NoInputCopyState? CopyPopup = null,
    BackgroundRetryNotification? BackgroundNotification = null);

/// <summary>
/// Inserts text via transient clipboard backup -> set -> Ctrl+V -> restore,
/// with Windows UIPI elevation guard to refuse blind SendInput into elevated windows.
/// </summary>
public sealed class TransientClipboardPaster : ITextInserter
{
    private readonly IClipboardAdapter _clipboard;
    private readonly IInputSimulator _inputSimulator;
    private readonly Func<CancellationToken, Task<WinFocusSnapshot>>? _focusSnapshotProvider;
    private readonly TimeSpan _restoreDelay;

    public TransientClipboardPaster(
        IClipboardAdapter clipboard,
        IInputSimulator inputSimulator,
        Func<CancellationToken, Task<WinFocusSnapshot>>? focusSnapshotProvider = null,
        bool restoreClipboard = true,
        TimeSpan? restoreDelay = null)
    {
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _inputSimulator = inputSimulator ?? throw new ArgumentNullException(nameof(inputSimulator));
        _focusSnapshotProvider = focusSnapshotProvider;
        RestoreClipboard = restoreClipboard;
        _restoreDelay = restoreDelay ?? TimeSpan.FromMilliseconds(120);
    }

    public bool RestoreClipboard { get; set; }

    public async Task InsertTextAsync(string text, CancellationToken cancellationToken = default)
    {
        WinFocusSnapshot? snapshot = _focusSnapshotProvider is not null
            ? await _focusSnapshotProvider(cancellationToken)
            : null;
        await PasteAsync(text, snapshot, cancellationToken);
    }

    public async Task PasteAsync(
        string text,
        WinFocusSnapshot? focusSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (focusSnapshot?.IsTargetElevated == true)
        {
            throw new UipiBlockedException();
        }

        string? originalClipboard = null;
        bool shouldRestore = RestoreClipboard;
        if (shouldRestore)
        {
            originalClipboard = await _clipboard.GetTextAsync(cancellationToken);
        }

        await _clipboard.SetTextAsync(text, cancellationToken);
        try
        {
            await _inputSimulator.SendCtrlVAsync(cancellationToken);
        }
        finally
        {
            if (shouldRestore)
            {
                if (_restoreDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_restoreDelay, cancellationToken);
                }

                if (originalClipboard is null)
                {
                    await _clipboard.ClearAsync(cancellationToken);
                }
                else
                {
                    await _clipboard.SetTextAsync(originalClipboard, cancellationToken);
                }
            }
        }
    }
}

/// <summary>
/// Evaluates focus, foreground window continuity, UIPI elevation, and background retry semantics
/// to decide between transient Ctrl+V paste, NoInputCopyState popup, or BackgroundRetryNotification.
/// </summary>
public sealed class SmartDeliveryRouter
{
    private readonly IWinFocusDetector _focusDetector;
    private readonly TransientClipboardPaster _paster;

    public SmartDeliveryRouter(
        IWinFocusDetector focusDetector,
        TransientClipboardPaster paster)
    {
        _focusDetector = focusDetector ?? throw new ArgumentNullException(nameof(focusDetector));
        _paster = paster ?? throw new ArgumentNullException(nameof(paster));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any clipboard/SendInput failure safely degrades to the Copy Popup without losing text.")]
    public async Task<DeliveryOutcome> DeliverAsync(
        RecordingRecord completedRecord,
        WinFocusSnapshot? originalFocus,
        bool isBackgroundRetry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completedRecord);

        if (isBackgroundRetry)
        {
            return new DeliveryOutcome(
                Pasted: false,
                BackgroundNotification: CreateBackgroundNotification(completedRecord));
        }

        WinFocusSnapshot currentFocus = await _focusDetector.GetFocusSnapshotAsync(cancellationToken);
        CopyPopupReason? blockReason = EvaluatePasteBlockReason(originalFocus, currentFocus);
        if (blockReason.HasValue)
        {
            return new DeliveryOutcome(
                Pasted: false,
                CopyPopup: CreateCopyPopupState(completedRecord, blockReason.Value));
        }

        string textToInsert = completedRecord.PolishedText ?? completedRecord.RawTranscript ?? string.Empty;
        try
        {
            await _paster.PasteAsync(textToInsert, currentFocus, cancellationToken);
            return new DeliveryOutcome(Pasted: true);
        }
        catch (UipiBlockedException)
        {
            return new DeliveryOutcome(
                Pasted: false,
                CopyPopup: CreateCopyPopupState(completedRecord, CopyPopupReason.TargetWindowElevated));
        }
        catch (Exception)
        {
            return new DeliveryOutcome(
                Pasted: false,
                CopyPopup: CreateCopyPopupState(completedRecord, CopyPopupReason.PasteFailed));
        }
    }

    public static CopyPopupReason? EvaluatePasteBlockReason(
        WinFocusSnapshot? originalFocus,
        WinFocusSnapshot currentFocus)
    {
        ArgumentNullException.ThrowIfNull(currentFocus);

        if (originalFocus is not null)
        {
            bool handleChanged = originalFocus.ForegroundWindowHandle != 0
                && currentFocus.ForegroundWindowHandle != 0
                && originalFocus.ForegroundWindowHandle != currentFocus.ForegroundWindowHandle;
            bool appChanged = !string.IsNullOrEmpty(originalFocus.TargetAppId)
                && !string.Equals(originalFocus.TargetAppId, currentFocus.TargetAppId, StringComparison.Ordinal);

            if (handleChanged || appChanged)
            {
                return CopyPopupReason.ForegroundWindowChanged;
            }
        }

        if (currentFocus.IsTargetElevated)
        {
            return CopyPopupReason.TargetWindowElevated;
        }

        if (!currentFocus.IsTextInputFocused)
        {
            return CopyPopupReason.NoTextInputFocused;
        }

        return null;
    }

    public static NoInputCopyState CreateCopyPopupState(RecordingRecord record, CopyPopupReason reason)
    {
        ArgumentNullException.ThrowIfNull(record);

        (string title, string subtitle) = reason switch
        {
            CopyPopupReason.NoTextInputFocused => (
                "游標目前不在文字輸入框",
                "未偵測到可輸入焦點，文字已安全寫入歷史紀錄，請一鍵複製。"),
            CopyPopupReason.ForegroundWindowChanged => (
                "前景視窗已切換",
                "轉錄期間前景視窗已改變，為避免誤貼至其他視窗，請一鍵複製。"),
            CopyPopupReason.TargetWindowElevated => (
                "系統管理員視窗無法直接貼上",
                "受限於 Windows UIPI 權限保護，無法自動送出 Ctrl+V，請點擊一鍵複製。"),
            CopyPopupReason.BackgroundRetryCompleted => (
                "背景補轉錄已完成",
                "先前的錄音已完成補轉錄並安全保存，請點擊下方按鈕複製。"),
            _ => (
                "轉錄完成（請手動複製）",
                "自動貼上未完成，文字已安全寫入歷史紀錄，請一鍵複製。"),
        };

        return new NoInputCopyState(record, reason, title, subtitle);
    }

    public static BackgroundRetryNotification CreateBackgroundNotification(RecordingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        string preview = record.PolishedText ?? record.RawTranscript ?? string.Empty;
        if (preview.Length > 80)
        {
            preview = string.Concat(preview.AsSpan(0, 80), "…");
        }

        return new BackgroundRetryNotification(
            record,
            Title: "背景補轉錄已完成",
            Message: string.IsNullOrWhiteSpace(preview)
                ? "錄音已完成補轉錄，可於歷史紀錄查看並複製。"
                : preview);
    }
}
