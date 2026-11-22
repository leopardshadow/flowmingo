using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Flowmingo.Core.Models;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Audio;

namespace Flowmingo.Win.UI;

public partial class HistoryWindow : Window
{
    private static readonly SolidColorBrush GreenBg = CreateBrush(0xFF, 0xDC, 0xFC, 0xE7);
    private static readonly SolidColorBrush GreenFg = CreateBrush(0xFF, 0x16, 0x65, 0x34);
    private static readonly SolidColorBrush AmberBg = CreateBrush(0xFF, 0xFE, 0xF3, 0xC7);
    private static readonly SolidColorBrush AmberFg = CreateBrush(0xFF, 0x92, 0x40, 0x0E);
    private static readonly SolidColorBrush RedBg = CreateBrush(0xFF, 0xFE, 0xE2, 0xE2);
    private static readonly SolidColorBrush RedFg = CreateBrush(0xFF, 0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush GrayBg = CreateBrush(0xFF, 0xE2, 0xE8, 0xF0);
    private static readonly SolidColorBrush GrayFg = CreateBrush(0xFF, 0x33, 0x41, 0x55);

    private readonly FlowmingoAppController _controller;
    private readonly IAudioPlaybackService _playbackService;
    private readonly Action _openSettingsAction;
    private readonly ObservableCollection<HistoryListItem> _items = [];
    private Guid? _selectedRecordId;

    public HistoryWindow(
        FlowmingoAppController controller,
        IAudioPlaybackService playbackService,
        Action openSettingsAction)
    {
        InitializeComponent();
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _playbackService = playbackService ?? throw new ArgumentNullException(nameof(playbackService));
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));

        RecordsListBox.ItemsSource = _items;
        _controller.PropertyChanged += OnControllerPropertyChanged;
        _playbackService.PlaybackStateChanged += OnPlaybackStateChanged;
        Loaded += OnWindowLoaded;
    }

    protected override void OnClosed(EventArgs e)
    {
        _controller.PropertyChanged -= OnControllerPropertyChanged;
        _playbackService.PlaybackStateChanged -= OnPlaybackStateChanged;
        _playbackService.StopPlayback();
        base.OnClosed(e);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Initial refresh failure should not crash History window load.")]
    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.RefreshRecordsAsync();
            RefreshView();
        }
        catch (Exception)
        {
            RefreshView();
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FlowmingoAppController.FilteredRecords)
            or nameof(FlowmingoAppController.Records)
            or nameof(FlowmingoAppController.StorageSummary)
            or nameof(FlowmingoAppController.CrashRecoveryBanner))
        {
            _ = Dispatcher.InvokeAsync(RefreshView);
        }
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e) =>
        _ = Dispatcher.InvokeAsync(UpdateSelectedDetailPanel);

    private void RefreshView()
    {
        HashSet<Guid> checkedIds = _items
            .Where(i => i.IsSelected)
            .Select(i => i.Record.Id)
            .ToHashSet();

        _items.Clear();
        foreach (RecordingRecord record in _controller.FilteredRecords)
        {
            _items.Add(new HistoryListItem(record)
            {
                IsSelected = checkedIds.Contains(record.Id),
            });
        }

        if (_selectedRecordId.HasValue)
        {
            HistoryListItem? matching = _items.FirstOrDefault(i => i.Record.Id == _selectedRecordId.Value);
            RecordsListBox.SelectedItem = matching ?? (_items.Count > 0 ? _items[0] : null);
        }
        else if (_items.Count > 0)
        {
            RecordsListBox.SelectedItem = _items[0];
        }

        if (!string.IsNullOrWhiteSpace(_controller.CrashRecoveryBanner))
        {
            CrashRecoveryBannerText.Text = _controller.CrashRecoveryBanner;
            CrashRecoveryBannerBorder.Visibility = Visibility.Visible;
        }
        else
        {
            CrashRecoveryBannerBorder.Visibility = Visibility.Collapsed;
        }

        StorageSummary summary = _controller.StorageSummary;
        StorageFooterText.Text = string.Create(
            CultureInfo.CurrentCulture,
            $"共 {_controller.Records.Count} 筆紀錄 · 音檔總容量 {FormatBytes(summary.TotalAudioBytes)}（已完成 {summary.CompletedAudioCount} 筆 / 受保護 {summary.ProtectedAudioCount} 筆）");
        CleanCompletedAudioButton.IsEnabled = summary.CompletedAudioCount > 0;

        UpdateSelectedDetailPanel();
    }

    private void UpdateSelectedDetailPanel()
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            _selectedRecordId = null;
            EmptyDetailText.Visibility = Visibility.Visible;
            DetailScrollViewer.Visibility = Visibility.Collapsed;
            return;
        }

        RecordingRecord record = item.Record;
        _selectedRecordId = record.Id;
        EmptyDetailText.Visibility = Visibility.Collapsed;
        DetailScrollViewer.Visibility = Visibility.Visible;

        DetailHeaderText.Text = record.CreatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.CurrentCulture);
        DetailStatusBadgeText.Text = item.StatusLabel;
        DetailMetaText.Text = item.MetadataLine;

        if ((record.ErrorKind.HasValue || !string.IsNullOrWhiteSpace(record.ErrorMessage))
            && record.Status != RecordingStatus.Completed)
        {
            DetailErrorText.Text = record.ErrorKind?.GetUserFacingSummary() ?? record.ErrorMessage ?? string.Empty;
            DetailErrorBorder.Visibility = Visibility.Visible;
        }
        else
        {
            DetailErrorBorder.Visibility = Visibility.Collapsed;
        }

        PolishedTextBox.Text = string.IsNullOrWhiteSpace(record.PolishedText)
            ? "（尚未產生潤飾後文字）"
            : record.PolishedText;
        RawTranscriptTextBox.Text = string.IsNullOrWhiteSpace(record.RawTranscript)
            ? "（尚未產生原始逐字稿）"
            : record.RawTranscript;

        CopyPolishedButton.IsEnabled = !string.IsNullOrWhiteSpace(record.PolishedText);
        CopyRawButton.IsEnabled = !string.IsNullOrWhiteSpace(record.RawTranscript);

        string? audioPath = _controller.GetAudioFilePath(record);
        bool hasAudioFile = !string.IsNullOrWhiteSpace(audioPath) && File.Exists(audioPath);

        PlayStopAudioButton.IsEnabled = hasAudioFile;
        RevealAudioButton.IsEnabled = hasAudioFile;
        DeleteAudioOnlyButton.IsEnabled = !string.IsNullOrWhiteSpace(record.AudioRelativePath);

        bool isThisPlaying = _playbackService.PlayingRecordId == record.Id && _playbackService.IsPlaying;
        PlayStopAudioButton.Content = isThisPlaying ? "暫停 / 停止播放" : "播放音檔";

        if (record.Status == RecordingStatus.CancelledSaved)
        {
            RetryOrTranscribeButton.Content = "轉成文字";
            RetryOrTranscribeButton.Visibility = Visibility.Visible;
        }
        else if (record.Status is RecordingStatus.RetryingScheduled or RecordingStatus.FailedActionRequired or RecordingStatus.RecordedPending)
        {
            RetryOrTranscribeButton.Content = "立即重試";
            RetryOrTranscribeButton.Visibility = Visibility.Visible;
        }
        else
        {
            RetryOrTranscribeButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        _controller.SetSearchQuery(SearchTextBox.Text);
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Text = string.Empty;
        _ = SearchTextBox.Focus();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        if (FilterPendingRadio.IsChecked == true)
        {
            _controller.SetHistoryFilter(HistoryFilter.PendingRetry);
        }
        else if (FilterCancelledRadio.IsChecked == true)
        {
            _controller.SetHistoryFilter(HistoryFilter.Cancelled);
        }
        else if (FilterCompletedRadio.IsChecked == true)
        {
            _controller.SetHistoryFilter(HistoryFilter.Completed);
        }
        else
        {
            _controller.SetHistoryFilter(HistoryFilter.All);
        }
    }

    private void OnSelectedRecordChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSelectedDetailPanel();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "UI refresh action isolates exceptions.")]
    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.RefreshRecordsAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "重新整理失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => _openSettingsAction();

    private void OnDismissBannerClick(object sender, RoutedEventArgs e)
    {
        _controller.ClearCrashRecoveryBanner();
        CrashRecoveryBannerBorder.Visibility = Visibility.Collapsed;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Clipboard action isolates COM exceptions.")]
    private async void OnCopyPolishedClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is HistoryListItem item && !string.IsNullOrWhiteSpace(item.Record.PolishedText))
        {
            try
            {
                await _controller.CopyTextAsync(item.Record.PolishedText);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "複製失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Clipboard action isolates COM exceptions.")]
    private async void OnCopyRawClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is HistoryListItem item && !string.IsNullOrWhiteSpace(item.Record.RawTranscript))
        {
            try
            {
                await _controller.CopyTextAsync(item.Record.RawTranscript);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "複製失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OnPlayStopAudioClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            return;
        }

        string? audioPath = _controller.GetAudioFilePath(item.Record);
        if (!string.IsNullOrWhiteSpace(audioPath) && File.Exists(audioPath))
        {
            _playbackService.TogglePlay(item.Record.Id, audioPath);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Launching Explorer is best-effort UI convenience.")]
    private void OnRevealAudioClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            return;
        }

        string? audioPath = _controller.GetAudioFilePath(item.Record);
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
        {
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{audioPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "開啟檔案位置失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Manual retry button reports failure via dialog.")]
    private async void OnRetryOrTranscribeClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            return;
        }

        try
        {
            RetryOrTranscribeButton.IsEnabled = false;
            _ = await _controller.TranscribeRecordingAsync(item.Record.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "轉錄失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RetryOrTranscribeButton.IsEnabled = true;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Delete handler reports errors via dialog.")]
    private async void OnDeleteAudioOnlyClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            "此操作將移除本機音檔以釋放空間，潤飾後文字與原始逐字稿將完整保留。確定繼續？",
            "僅刪除音檔（保留文字）",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        if (_playbackService.PlayingRecordId == item.Record.Id)
        {
            _playbackService.StopPlayback();
        }

        try
        {
            await _controller.DeleteAudioOnlyAsync(item.Record.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "刪除音檔失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Delete handler reports errors via dialog.")]
    private async void OnDeleteRecordAndAudioClick(object sender, RoutedEventArgs e)
    {
        if (RecordsListBox.SelectedItem is not HistoryListItem item)
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            "此操作將永久刪除整筆文字紀錄與對應音檔，無法復原。確定繼續？",
            "刪除整筆紀錄與音檔",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        if (_playbackService.PlayingRecordId == item.Record.Id)
        {
            _playbackService.StopPlayback();
        }

        try
        {
            await _controller.DeleteRecordAsync(item.Record.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "刪除失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Batch delete handler reports errors via dialog.")]
    private async void OnBatchDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        Guid[] selectedIds = _items.Where(i => i.IsSelected).Select(i => i.Record.Id).ToArray();
        if (selectedIds.Length == 0)
        {
            MessageBox.Show(this, "請先勾選至少一筆紀錄。", "批次刪除", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"確定要永久刪除已勾選的 {selectedIds.Length} 筆紀錄與對應音檔嗎？",
            "確認批次刪除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _playbackService.StopPlayback();
        try
        {
            _ = await _controller.DeleteRecordsBatchAsync(selectedIds, AudioDeletionMode.DeleteRecordAndAudio);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "批次刪除失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Clean completed audio handler reports errors via dialog.")]
    private async void OnCleanCompletedAudioClick(object sender, RoutedEventArgs e)
    {
        MessageBoxResult confirm = MessageBox.Show(
            this,
            "僅刪除狀態為「已完成」的本機音檔；文字逐字稿以及待重試、失敗或已取消的音檔都將完整保留。確定清理？",
            "僅清理已完成音檔（保留文字）",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _playbackService.StopPlayback();
        try
        {
            int cleaned = await _controller.CleanCompletedAudioOnlyAsync();
            MessageBox.Show(
                this,
                $"已清理 {cleaned} 筆已完成錄音的音檔（文字完整保留）。",
                "清理完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "清理失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static SolidColorBrush CreateBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        double kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB");
        }

        double mb = kb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F2} MB");
    }

    private sealed class HistoryListItem(RecordingRecord record)
    {
        public RecordingRecord Record { get; } = record;
        public bool IsSelected { get; set; }

        public string TimestampDisplay =>
            Record.CreatedAt.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.CurrentCulture);

        public string PreviewText =>
            !string.IsNullOrWhiteSpace(Record.PolishedText)
                ? Record.PolishedText
                : !string.IsNullOrWhiteSpace(Record.RawTranscript)
                    ? Record.RawTranscript
                    : Record.Status == RecordingStatus.CancelledSaved
                        ? "已取消（已保留音檔，可轉成文字）"
                        : "尚無文字內容（音檔已安全保存）";

        public string MetadataLine
        {
            get
            {
                int sec = Math.Max(0, (int)Math.Round(Record.DurationSeconds));
                string duration = string.Create(CultureInfo.InvariantCulture, $"{sec / 60:00}:{sec % 60:00}");
                string mic = string.IsNullOrWhiteSpace(Record.MicDeviceName) ? "預設麥克風" : Record.MicDeviceName;
                string audio = Record.AudioFormat.HasValue && Record.AudioSizeBytes > 0
                    ? string.Create(CultureInfo.InvariantCulture, $" · {Record.AudioFormat.Value.ToWireValue().ToUpperInvariant()} {FormatBytes(Record.AudioSizeBytes)}")
                    : string.Empty;
                return $"{duration} · {mic}{audio}";
            }
        }

        public string StatusLabel => Record.Status switch
        {
            RecordingStatus.Recording => "錄音中",
            RecordingStatus.CancelledSaved => "已取消",
            RecordingStatus.RecordedPending => "待轉錄",
            RecordingStatus.Transcribing => "轉錄中",
            RecordingStatus.RetryingScheduled => "待重試",
            RecordingStatus.FailedActionRequired => "需處理",
            RecordingStatus.Completed => "已完成",
            _ => "未知",
        };

        public Brush BadgeBackground => Record.Status switch
        {
            RecordingStatus.Completed => GreenBg,
            RecordingStatus.RetryingScheduled or RecordingStatus.RecordedPending or RecordingStatus.Transcribing => AmberBg,
            RecordingStatus.FailedActionRequired or RecordingStatus.Recording => RedBg,
            _ => GrayBg,
        };

        public Brush BadgeForeground => Record.Status switch
        {
            RecordingStatus.Completed => GreenFg,
            RecordingStatus.RetryingScheduled or RecordingStatus.RecordedPending or RecordingStatus.Transcribing => AmberFg,
            RecordingStatus.FailedActionRequired or RecordingStatus.Recording => RedFg,
            _ => GrayFg,
        };
    }
}
