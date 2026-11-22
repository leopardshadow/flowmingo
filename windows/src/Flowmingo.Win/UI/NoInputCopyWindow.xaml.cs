using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Flowmingo.Win.SystemServices;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Delivery;

namespace Flowmingo.Win.UI;

public partial class NoInputCopyWindow : Window
{
    private readonly FlowmingoAppController _controller;
    private readonly Action _openHistoryAction;
    private NoInputCopyState? _currentState;

    public NoInputCopyWindow(FlowmingoAppController controller, Action openHistoryAction)
    {
        InitializeComponent();
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _openHistoryAction = openHistoryAction ?? throw new ArgumentNullException(nameof(openHistoryAction));
    }

    public void ShowForState(NoInputCopyState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _currentState = state;
        TitleText.Text = state.Title;
        SubtitleText.Text = state.Subtitle;
        PolishedRadio.IsChecked = true;
        CopyButton.Content = "複製文字";
        UpdateDisplayedText();

        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 20;
        Top = workArea.Top + 20;

        if (!IsVisible)
        {
            Show();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.ApplyNoActivateStyle(hwnd);
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void UpdateDisplayedText()
    {
        if (ResultTextBox is null || RawRadio is null || CopyButton is null)
        {
            return;
        }

        if (_currentState is null)
        {
            ResultTextBox.Text = string.Empty;
            CopyButton.IsEnabled = false;
            return;
        }

        bool showRaw = RawRadio.IsChecked == true;
        string text = showRaw
            ? (_currentState.Record.RawTranscript ?? string.Empty)
            : (_currentState.Record.PolishedText ?? _currentState.Record.RawTranscript ?? string.Empty);

        ResultTextBox.Text = string.IsNullOrEmpty(text) ? "（無可顯示文字）" : text;
        CopyButton.IsEnabled = !string.IsNullOrEmpty(text);
    }

    private void OnTrackToggleChanged(object sender, RoutedEventArgs e) => UpdateDisplayedText();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Clipboard copy handler must not crash UI window.")]
    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_currentState is null)
        {
            return;
        }

        Guid stateId = _currentState.Record.Id;
        bool showRaw = RawRadio.IsChecked == true;
        string text = showRaw
            ? (_currentState.Record.RawTranscript ?? string.Empty)
            : (_currentState.Record.PolishedText ?? _currentState.Record.RawTranscript ?? string.Empty);

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            await _controller.CopyTextAsync(text);
            CopyButton.Content = "已複製 ✓";
            await Task.Delay(550);
            if (IsStillDisplaying(stateId))
            {
                _controller.DismissCopyPopup();
                Hide();
            }
        }
        catch (Exception)
        {
            CopyButton.Content = "複製失敗";
        }
    }

    private bool IsStillDisplaying(Guid recordId) => _currentState?.Record.Id == recordId;

    private void OnOpenHistoryClick(object sender, RoutedEventArgs e)
    {
        _controller.DismissCopyPopup();
        Hide();
        _openHistoryAction();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _controller.DismissCopyPopup();
        Hide();
    }
}
