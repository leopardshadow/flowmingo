using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Flowmingo.Core.Models;
using Flowmingo.Win.SystemServices;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Audio;

namespace Flowmingo.Win.UI;

public partial class FloatingHudWindow : Window
{
    private static readonly SolidColorBrush RecordingBorderBrush = CreateFrozenBrush(0xCC, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush WarningBorderBrush = CreateFrozenBrush(0xEE, 0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush CompletedBorderBrush = CreateFrozenBrush(0xCC, 0x22, 0xC5, 0x5E);
    private static readonly SolidColorBrush NeutralBorderBrush = CreateFrozenBrush(0x88, 0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush RedDotBrush = CreateFrozenBrush(0xFF, 0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush AmberDotBrush = CreateFrozenBrush(0xFF, 0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush SubtleTextBrush = CreateFrozenBrush(0xFF, 0xCB, 0xD5, 0xE1);
    private static readonly SolidColorBrush AmberTextBrush = CreateFrozenBrush(0xFF, 0xFB, 0xBF, 0x24);

    private readonly FlowmingoAppController _controller;
    private readonly Action _openSettingsAction;
    private readonly ObservableCollection<WaveformBarItem> _bars = [];
    private readonly DispatcherTimer _pulseTimer;
    private readonly DispatcherTimer _retryCountdownTimer;
    private bool _pulseDim;
    private bool _suppressMicSelectionEvent;
    private Guid? _actionRecordId;
    private bool _actionOpensSettings;
    private DateTimeOffset? _nextRetryAt;
    private bool _hasUserDragged;
    private HudStateKind _lastRenderedKind = HudStateKind.Idle;
    private bool _lastSilentWarningRendered;

    public FloatingHudWindow(FlowmingoAppController controller, Action openSettingsAction)
    {
        InitializeComponent();
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));

        for (int i = 0; i < FlowmingoAppController.WaveformBarCount; i++)
        {
            _bars.Add(new WaveformBarItem { BarHeight = 4, BarBrush = RedDotBrush });
        }

        WaveformItemsControl.ItemsSource = _bars;

        _pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseDim = !_pulseDim;
            StatusDot.Opacity = _pulseDim ? 0.35 : 1.0;
        };

        _retryCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _retryCountdownTimer.Tick += (_, _) => UpdateRetryCountdownText();

        _controller.PropertyChanged += OnControllerPropertyChanged;
    }

    public void RefreshFromController()
    {
        HudState state = _controller.HudState;
        if (state.Kind == HudStateKind.Idle)
        {
            _pulseTimer.Stop();
            _retryCountdownTimer.Stop();
            _nextRetryAt = null;
            _hasUserDragged = false;
            _lastRenderedKind = HudStateKind.Idle;
            _lastSilentWarningRendered = false;
            Hide();
            return;
        }

        bool isSilentNow = state.Kind == HudStateKind.Recording
            && (state.SilentInputWarning || _controller.IsSilentWarningActive);
        bool layoutChanged = state.Kind != _lastRenderedKind || isSilentNow != _lastSilentWarningRendered;

        switch (state.Kind)
        {
            case HudStateKind.Recording:
                _retryCountdownTimer.Stop();
                _nextRetryAt = null;
                RenderRecordingState(isSilentNow);
                break;
            case HudStateKind.Transcribing:
                _retryCountdownTimer.Stop();
                _nextRetryAt = null;
                RenderStatusState(
                    NeutralBorderBrush,
                    "正在轉錄與書面整理中...",
                    "音檔已安全存檔於本機。",
                    showAction: false);
                break;
            case HudStateKind.Retrying:
                _actionRecordId = state.RecordId;
                _actionOpensSettings = false;
                _nextRetryAt = state.NextRetryAt;
                RenderStatusState(
                    WarningBorderBrush,
                    state.ErrorKind?.GetUserFacingSummary() ?? "正在排程自動重試...",
                    FormatRetryCountdown(state.NextRetryAt),
                    showAction: true,
                    actionLabel: "立即重試");
                if (_nextRetryAt.HasValue && !_retryCountdownTimer.IsEnabled)
                {
                    _retryCountdownTimer.Start();
                }

                break;
            case HudStateKind.ActionRequired:
                _retryCountdownTimer.Stop();
                _nextRetryAt = null;
                _actionRecordId = state.RecordId;
                _actionOpensSettings = true;
                RenderStatusState(
                    RecordingBorderBrush,
                    state.ErrorKind?.GetUserFacingSummary() ?? "需要人工處理。",
                    "原始音檔已完整保留於歷史紀錄。",
                    showAction: true,
                    actionLabel: "開啟設定");
                break;
            case HudStateKind.Completed:
                _retryCountdownTimer.Stop();
                _nextRetryAt = null;
                RenderStatusState(
                    CompletedBorderBrush,
                    "✓ 轉錄完成",
                    null,
                    showAction: false);
                break;
        }

        _lastRenderedKind = state.Kind;
        _lastSilentWarningRendered = isSilentNow;

        if (!_hasUserDragged && (layoutChanged || !IsVisible))
        {
            PositionBottomCenter();
        }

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

    protected override void OnClosed(EventArgs e)
    {
        _pulseTimer.Stop();
        _retryCountdownTimer.Stop();
        _controller.PropertyChanged -= OnControllerPropertyChanged;
        base.OnClosed(e);
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            _hasUserDragged = true;
            DragMove();
        }
    }

    private void UpdateRetryCountdownText()
    {
        if (!_nextRetryAt.HasValue)
        {
            _retryCountdownTimer.Stop();
            return;
        }

        StatusDetailText.Text = FormatRetryCountdown(_nextRetryAt);
        StatusDetailText.Visibility = Visibility.Visible;
    }

    private static string FormatRetryCountdown(DateTimeOffset? nextRetryAt)
    {
        if (!nextRetryAt.HasValue)
        {
            return "音檔已完整保留，恢復連線後將自動補送。";
        }

        int remaining = Math.Max(0, (int)Math.Ceiling((nextRetryAt.Value - DateTimeOffset.UtcNow).TotalSeconds));
        return remaining > 0
            ? string.Create(CultureInfo.InvariantCulture, $"將於 {remaining} 秒後自動重試（音檔已完整保留）")
            : "正在自動重試...";
    }

    private void RenderRecordingState(bool isSilent)
    {
        RecordingPanel.Visibility = Visibility.Visible;
        StatusPanel.Visibility = Visibility.Collapsed;
        if (!_pulseTimer.IsEnabled)
        {
            _pulseTimer.Start();
        }

        CardBorder.BorderBrush = isSilent ? WarningBorderBrush : RecordingBorderBrush;
        StatusDot.Fill = isSilent ? AmberDotBrush : RedDotBrush;

        string micName = string.IsNullOrWhiteSpace(_controller.ActiveMicName)
            ? "系統預設麥克風"
            : _controller.ActiveMicName;
        string triggerName = _controller.Settings.ResolveHotkeyTriggerKey().DisplayName;

        if (isSilent)
        {
            MicStatusText.Text = $"連續 3 秒未偵測到聲音（{micName}）— 可立即切換麥克風";
            MicStatusText.Foreground = AmberTextBrush;
            if (QuickMicComboBox.Visibility != Visibility.Visible)
            {
                PopulateQuickMicSwitcher();
                QuickMicComboBox.Visibility = Visibility.Visible;
            }
        }
        else
        {
            MicStatusText.Text = $"麥克風：{micName} · {triggerName} 結束 · Esc 取消";
            MicStatusText.Foreground = SubtleTextBrush;
            QuickMicComboBox.Visibility = Visibility.Collapsed;
        }

        UpdateElapsedAndWaveform(isSilent);
    }

    private void RenderStatusState(
        Brush borderBrush,
        string headline,
        string? detail,
        bool showAction,
        string actionLabel = "")
    {
        _pulseTimer.Stop();
        RecordingPanel.Visibility = Visibility.Collapsed;
        StatusPanel.Visibility = Visibility.Visible;

        CardBorder.BorderBrush = borderBrush;
        StatusHeadlineText.Text = headline;

        if (!string.IsNullOrWhiteSpace(detail))
        {
            StatusDetailText.Text = detail;
            StatusDetailText.Visibility = Visibility.Visible;
        }
        else
        {
            StatusDetailText.Visibility = Visibility.Collapsed;
        }

        StatusActionButton.Content = actionLabel;
        StatusActionButton.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateElapsedAndWaveform(bool isSilent)
    {
        int totalSeconds = Math.Max(0, (int)_controller.RecordingElapsedSeconds);
        ElapsedTimeText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{totalSeconds / 60:00}:{totalSeconds % 60:00}");

        IReadOnlyList<float> levels = _controller.WaveformLevels;
        SolidColorBrush barBrush = isSilent ? AmberDotBrush : RedDotBrush;
        int count = Math.Min(_bars.Count, levels.Count);
        for (int i = 0; i < count; i++)
        {
            _bars[i].BarHeight = Math.Max(4.0, levels[i] * 24.0);
            _bars[i].BarBrush = barBrush;
        }
    }

    private void PopulateQuickMicSwitcher()
    {
        _suppressMicSelectionEvent = true;
        try
        {
            List<AudioInputDevice> items = [new(string.Empty, "系統預設麥克風", IsDefault: true)];
            items.AddRange(_controller.AvailableMicrophones);
            QuickMicComboBox.ItemsSource = items;

            string preferred = _controller.Settings.PreferredMicrophoneId ?? string.Empty;
            AudioInputDevice? match = items.FirstOrDefault(d =>
                string.Equals(d.Id, preferred, StringComparison.OrdinalIgnoreCase));
            QuickMicComboBox.SelectedItem = match ?? items[0];
        }
        finally
        {
            _suppressMicSelectionEvent = false;
        }
    }

    private void PositionBottomCenter()
    {
        UpdateLayout();
        Rect workArea = SystemParameters.WorkArea;
        double width = ActualWidth > 0 ? ActualWidth : 420;
        double height = ActualHeight > 0 ? ActualHeight : 96;
        Left = workArea.Left + ((workArea.Width - width) / 2.0);
        Top = workArea.Bottom - height - 32.0;
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FlowmingoAppController.WaveformLevels)
            or nameof(FlowmingoAppController.RecordingElapsedSeconds))
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                HudState state = _controller.HudState;
                if (state.Kind == HudStateKind.Recording)
                {
                    bool isSilent = state.SilentInputWarning || _controller.IsSilentWarningActive;
                    UpdateElapsedAndWaveform(isSilent);
                }
            });
            return;
        }

        if (e.PropertyName == nameof(FlowmingoAppController.AvailableMicrophones))
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (QuickMicComboBox.Visibility == Visibility.Visible && !QuickMicComboBox.IsDropDownOpen)
                {
                    PopulateQuickMicSwitcher();
                }
            });
            return;
        }

        if (e.PropertyName is nameof(FlowmingoAppController.HudState)
            or nameof(FlowmingoAppController.IsSilentWarningActive)
            or nameof(FlowmingoAppController.ActiveMicName))
        {
            _ = Dispatcher.InvokeAsync(RefreshFromController);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "WPF click handler isolates errors cleanly.")]
    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.CancelRecordingAsync();
        }
        catch (Exception)
        {
            // Status updated by controller.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "WPF click handler isolates errors cleanly.")]
    private async void OnFinishClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.StopRecordingAndTranscribeAsync();
        }
        catch (Exception)
        {
            // Status updated by controller.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "WPF combo selection handler isolates live mic switch errors.")]
    private async void OnQuickMicSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMicSelectionEvent || QuickMicComboBox.SelectedItem is not AudioInputDevice device)
        {
            return;
        }

        try
        {
            await _controller.SwitchMicrophoneAsync(string.IsNullOrEmpty(device.Id) ? null : device.Id);
        }
        catch (Exception)
        {
            // Status updated by controller.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "WPF status button handler isolates retry errors.")]
    private async void OnStatusActionClick(object sender, RoutedEventArgs e)
    {
        if (_actionOpensSettings)
        {
            _controller.DismissHud();
            _openSettingsAction();
            return;
        }

        if (_actionRecordId.HasValue)
        {
            try
            {
                _ = await _controller.RetryRecordingAsync(_actionRecordId.Value);
            }
            catch (Exception)
            {
                // Status updated by controller.
            }
        }
    }

    private void OnDismissClick(object sender, RoutedEventArgs e) => _controller.DismissHud();

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private sealed class WaveformBarItem : INotifyPropertyChanged
    {
        private double _barHeight = 4;
        private Brush _barBrush = RedDotBrush;

        public event PropertyChangedEventHandler? PropertyChanged;

        public double BarHeight
        {
            get => _barHeight;
            set
            {
                if (Math.Abs(_barHeight - value) > 0.25)
                {
                    _barHeight = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BarHeight)));
                }
            }
        }

        public Brush BarBrush
        {
            get => _barBrush;
            set
            {
                if (!ReferenceEquals(_barBrush, value))
                {
                    _barBrush = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BarBrush)));
                }
            }
        }
    }
}
