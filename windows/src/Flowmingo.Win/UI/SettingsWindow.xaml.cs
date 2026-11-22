using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Flowmingo.Core.Models;
using Flowmingo.Core.Provider;
using Flowmingo.Core.Sync;
using Flowmingo.WinKit.App;
using Flowmingo.WinKit.Audio;
using Flowmingo.WinKit.Settings;
using Microsoft.Win32;

namespace Flowmingo.Win.UI;

public partial class SettingsWindow : Window
{
    private readonly FlowmingoAppController _controller;
    private readonly string _recordingsFolderPath;
    private readonly Func<bool> _isHotkeyActiveProvider;
    private readonly ObservableCollection<DictionaryRowItem> _dictionaryItems = [];
    private Guid? _editingDictionaryId;
    private bool _loadingState;

    public SettingsWindow(
        FlowmingoAppController controller,
        string recordingsFolderPath,
        Func<bool> isHotkeyActiveProvider)
    {
        InitializeComponent();
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _recordingsFolderPath = recordingsFolderPath ?? throw new ArgumentNullException(nameof(recordingsFolderPath));
        _isHotkeyActiveProvider = isHotkeyActiveProvider ?? throw new ArgumentNullException(nameof(isHotkeyActiveProvider));

        DictionaryListBox.ItemsSource = _dictionaryItems;
        _controller.PropertyChanged += OnControllerPropertyChanged;
        Loaded += OnWindowLoaded;
        Closed += (_, _) => _controller.PropertyChanged -= OnControllerPropertyChanged;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Initial settings load failure should not crash the window.")]
    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadInitialStateAsync();
        }
        catch (Exception ex)
        {
            ConnectionStatusText.Text = $"載入設定發生錯誤：{ex.Message}";
        }
    }

    private async Task LoadInitialStateAsync()
    {
        _loadingState = true;
        try
        {
            string? existingKey = await _controller.GetApiKeyAsync();
            if (!string.IsNullOrWhiteSpace(existingKey))
            {
                ApiKeyPasswordBox.Password = existingKey;
                ConnectionStatusText.Text = "已從 Windows DPAPI 安全載入本機 API Key。";
            }
            else
            {
                ConnectionStatusText.Text = "尚未設定 Gemini API Key。";
            }

            string? existingGistToken = await _controller.GetGistTokenAsync();
            if (!string.IsNullOrWhiteSpace(existingGistToken))
            {
                GistTokenPasswordBox.Password = existingGistToken;
            }

            ModelComboBox.ItemsSource = GeminiModelPresets.All;
            ModelComboBox.Text = _controller.Settings.Model;

            AppSettings settings = _controller.Settings;
            TriggerRightAltRadio.IsChecked = settings.TriggerKey == TriggerKeyPreset.RightAlt;
            TriggerRightCtrlRadio.IsChecked = settings.TriggerKey == TriggerKeyPreset.RightCtrl;
            TriggerCustomRadio.IsChecked = settings.TriggerKey == TriggerKeyPreset.Custom;
            CustomVkTextBox.Text = string.Create(CultureInfo.InvariantCulture, $"0x{settings.CustomTriggerVkCode:X2}");
            CustomVkTextBox.IsEnabled = settings.TriggerKey == TriggerKeyPreset.Custom;

            LaunchAtStartupCheckBox.IsChecked = settings.LaunchAtStartup;
            RestoreClipboardCheckBox.IsChecked = settings.RestoreClipboardAfterPaste;
            DisableThinkingCheckBox.IsChecked = settings.DisableThinking;

            GistIdTextBox.Text = settings.GistId ?? string.Empty;
            GistAutoSyncCheckBox.IsChecked = settings.GistSyncEnabled;

            RefreshMicrophonesUi();
            await _controller.RefreshDictionaryAsync();
            RefreshDictionaryList();
            RefreshGistSyncUi();
            RefreshDiagnosticsUi();
        }
        finally
        {
            _loadingState = false;
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FlowmingoAppController.DictionaryEntries)
            or nameof(FlowmingoAppController.IsDictionarySyncing)
            or nameof(FlowmingoAppController.DictionarySyncStatus)
            or nameof(FlowmingoAppController.LastDictionarySyncAt)
            or nameof(FlowmingoAppController.HasGistToken)
            or nameof(FlowmingoAppController.Settings))
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (e.PropertyName == nameof(FlowmingoAppController.DictionaryEntries))
                {
                    RefreshDictionaryList();
                }

                RefreshGistSyncUi();
            });
        }
    }

    private void RefreshGistSyncUi()
    {
        SyncDictionaryNowButton.IsEnabled = !_controller.IsDictionarySyncing;
        SyncDictionaryNowButton.Content = _controller.IsDictionarySyncing ? "同步中..." : "立即同步";

        if (!GistIdTextBox.IsFocused)
        {
            string expectedId = _controller.Settings.GistId ?? string.Empty;
            if (!string.Equals(GistIdTextBox.Text, expectedId, StringComparison.Ordinal))
            {
                GistIdTextBox.Text = expectedId;
            }
        }

        string statusPart = !string.IsNullOrWhiteSpace(_controller.DictionarySyncStatus)
            ? _controller.DictionarySyncStatus
            : _controller.HasGistToken
                ? "已就緒（每 5 分鐘自動批次同步，或點擊「立即同步」）"
                : "尚未設定 GitHub Token（僅本機 SQLite 儲存，設定後即可與 macOS / Android 同步）";

        string timePart = _controller.LastDictionarySyncAt.HasValue
            ? $" · 最後同步：{_controller.LastDictionarySyncAt.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : string.Empty;

        GistSyncStatusText.Text = statusPart + timePart;
    }

    private void RefreshMicrophonesUi()
    {
        _controller.RefreshMicrophones();
        List<AudioInputDevice> micChoices = [new(string.Empty, "系統預設麥克風", IsDefault: true)];
        micChoices.AddRange(_controller.AvailableMicrophones);
        DefaultMicComboBox.ItemsSource = micChoices;

        string preferred = _controller.Settings.PreferredMicrophoneId ?? string.Empty;
        AudioInputDevice? selected = micChoices.FirstOrDefault(m =>
            string.Equals(m.Id, preferred, StringComparison.OrdinalIgnoreCase));
        DefaultMicComboBox.SelectedItem = selected ?? micChoices[0];
        DiagnosticsMicListBox.ItemsSource = _controller.AvailableMicrophones;
    }

    private void RefreshDictionaryList()
    {
        _dictionaryItems.Clear();
        foreach (DictionaryEntry entry in _controller.DictionaryEntries)
        {
            _dictionaryItems.Add(new DictionaryRowItem(entry));
        }
    }

    private void RefreshDiagnosticsUi()
    {
        bool hotkeyActive = _isHotkeyActiveProvider();
        string triggerName = _controller.Settings.ResolveHotkeyTriggerKey().DisplayName;
        HotkeyDiagnosticsText.Text = hotkeyActive
            ? $"全域快捷鍵狀態：已啟用（目前觸發鍵：{triggerName}）"
            : "全域快捷鍵狀態：尚未啟用";

        StorageSummary s = _controller.StorageSummary;
        StorageDiagnosticsText.Text = string.Create(
            CultureInfo.CurrentCulture,
            $"本機錄音 Vault：共 {_controller.Records.Count} 筆紀錄，受保護未完成音檔 {s.ProtectedAudioCount} 筆，已完成音檔 {s.CompletedAudioCount} 筆。");
    }

    private void OnTriggerPresetChanged(object sender, RoutedEventArgs e)
    {
        if (CustomVkTextBox is not null)
        {
            CustomVkTextBox.IsEnabled = TriggerCustomRadio.IsChecked == true;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "API key save reports errors to status text.")]
    private async void OnSaveApiKeyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.SaveApiKeyAsync(ApiKeyPasswordBox.Password);
            ConnectionStatusText.Foreground = Brushes.ForestGreen;
            ConnectionStatusText.Text = string.IsNullOrWhiteSpace(ApiKeyPasswordBox.Password)
                ? "已清除本機 API Key。"
                : "已透過 Windows DPAPI 加密儲存 Gemini API Key。";
        }
        catch (Exception ex)
        {
            ConnectionStatusText.Foreground = Brushes.Firebrick;
            ConnectionStatusText.Text = $"儲存 API Key 失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Connection test handler reports errors cleanly in UI.")]
    private async void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        TestConnectionButton.IsEnabled = false;
        ConnectionStatusText.Foreground = Brushes.SlateGray;
        ConnectionStatusText.Text = "正在測試 Gemini API 連線...";
        try
        {
            string model = string.IsNullOrWhiteSpace(ModelComboBox.Text)
                ? GeminiModelPresets.DefaultModel
                : ModelComboBox.Text.Trim();
            ConnectionTestResult result = await _controller.TestConnectionAsync(
                apiKeyOverride: ApiKeyPasswordBox.Password,
                modelOverride: model);

            ConnectionStatusText.Foreground = result.IsSuccess ? Brushes.ForestGreen : Brushes.Firebrick;
            ConnectionStatusText.Text = result.Message;
        }
        catch (Exception ex)
        {
            ConnectionStatusText.Foreground = Brushes.Firebrick;
            ConnectionStatusText.Text = $"連線測試失敗：{ex.Message}";
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Settings save reports validation/IO errors in UI.")]
    private async void OnSaveGeneralSettingsClick(object sender, RoutedEventArgs e)
    {
        TriggerKeyPreset preset = TriggerRightCtrlRadio.IsChecked == true
            ? TriggerKeyPreset.RightCtrl
            : TriggerCustomRadio.IsChecked == true
                ? TriggerKeyPreset.Custom
                : TriggerKeyPreset.RightAlt;

        int customVk = HotkeyTriggerKey.RightAltVirtualKey;
        if (preset == TriggerKeyPreset.Custom)
        {
            if (!TryParseVirtualKey(CustomVkTextBox.Text, out customVk)
                || customVk is HotkeyTriggerKey.LeftAltVirtualKey or HotkeyTriggerKey.LeftCtrlVirtualKey)
            {
                MessageBox.Show(
                    this,
                    "請輸入有效的虛擬鍵代碼（例如 0x7C 代表 F13；不可使用 Left Alt 或 Left Ctrl）。",
                    "無效的自訂按鍵",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        string selectedModel = string.IsNullOrWhiteSpace(ModelComboBox.Text)
            ? GeminiModelPresets.DefaultModel
            : ModelComboBox.Text.Trim();
        string? preferredMicId = DefaultMicComboBox.SelectedItem is AudioInputDevice mic && !string.IsNullOrEmpty(mic.Id)
            ? mic.Id
            : null;

        AppSettings updated = _controller.Settings with
        {
            Model = selectedModel,
            TriggerKey = preset,
            CustomTriggerVkCode = customVk,
            PreferredMicrophoneId = preferredMicId,
            LaunchAtStartup = LaunchAtStartupCheckBox.IsChecked == true,
            RestoreClipboardAfterPaste = RestoreClipboardCheckBox.IsChecked == true,
            DisableThinking = DisableThinkingCheckBox.IsChecked == true,
        };

        try
        {
            await _controller.UpdateSettingsAsync(updated);
            GeneralSettingsStatusText.Text = "已儲存並立即套用。";
            RefreshDiagnosticsUi();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "儲存設定失敗", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnDictionarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DictionaryListBox.SelectedItem is not DictionaryRowItem row)
        {
            return;
        }

        _editingDictionaryId = row.Entry.Id;
        DictTermTextBox.Text = row.Entry.Term;
        DictAliasesTextBox.Text = string.Join(", ", row.Entry.Hints);
        DictNoteTextBox.Text = row.Entry.Note ?? string.Empty;
        DictEnabledCheckBox.IsChecked = row.Entry.Enabled;
    }

    private void OnClearDictionaryFormClick(object sender, RoutedEventArgs e) => ClearDictionaryForm();

    private void ClearDictionaryForm()
    {
        _editingDictionaryId = null;
        DictTermTextBox.Text = string.Empty;
        DictAliasesTextBox.Text = string.Empty;
        DictNoteTextBox.Text = string.Empty;
        DictEnabledCheckBox.IsChecked = true;
        DictionaryListBox.SelectedItem = null;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Dictionary save handler reports errors cleanly.")]
    private async void OnSaveDictionaryEntryClick(object sender, RoutedEventArgs e)
    {
        string term = DictTermTextBox.Text.Trim();
        if (string.IsNullOrEmpty(term))
        {
            DictStatusText.Text = "請輸入標準拼法（term）。";
            return;
        }

        IReadOnlyList<string> hints = DictionaryAliasParser.ParseAliases(DictAliasesTextBox.Text);
        string? note = string.IsNullOrWhiteSpace(DictNoteTextBox.Text) ? null : DictNoteTextBox.Text.Trim();

        var entry = new DictionaryEntry
        {
            Id = _editingDictionaryId ?? Guid.NewGuid(),
            Term = term,
            Hints = hints,
            Note = note,
            Enabled = DictEnabledCheckBox.IsChecked == true,
        };

        try
        {
            await _controller.SaveDictionaryEntryAsync(entry);
            RefreshDictionaryList();
            ClearDictionaryForm();
            DictStatusText.Text = $"已儲存詞條「{term}」。";
        }
        catch (Exception ex)
        {
            DictStatusText.Text = $"儲存詞條失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Dictionary toggle handler reports errors cleanly.")]
    private async void OnToggleDictionaryEnabledClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not Guid id)
        {
            return;
        }

        DictionaryEntry? existing = _controller.DictionaryEntries.FirstOrDefault(d => d.Id == id);
        if (existing is null)
        {
            return;
        }

        try
        {
            await _controller.SaveDictionaryEntryAsync(existing with { Enabled = cb.IsChecked == true });
            RefreshDictionaryList();
        }
        catch (Exception ex)
        {
            DictStatusText.Text = $"更新啟用狀態失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Dictionary delete handler reports errors cleanly.")]
    private async void OnDeleteDictionaryEntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not Guid id)
        {
            return;
        }

        try
        {
            await _controller.DeleteDictionaryEntryAsync(id);
            RefreshDictionaryList();
            if (_editingDictionaryId == id)
            {
                ClearDictionaryForm();
            }

            DictStatusText.Text = "已刪除字典詞條。";
        }
        catch (Exception ex)
        {
            DictStatusText.Text = $"刪除詞條失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "JSON export reports errors to user.")]
    private async void OnExportDictionaryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "JSON 檔案 (*.json)|*.json",
            FileName = "flowmingo-dictionary.json",
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = await _controller.ExportDictionaryJsonAsync();
            await File.WriteAllTextAsync(dialog.FileName, json, Encoding.UTF8);
            DictStatusText.Text = $"已匯出 {_controller.DictionaryEntries.Count} 筆字典詞條。";
        }
        catch (Exception ex)
        {
            DictStatusText.Text = $"匯出失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "JSON import reports errors to user.")]
    private async void OnImportDictionaryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "JSON 檔案 (*.json)|*.json",
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8);
            int count = await _controller.ImportDictionaryJsonAsync(json);
            RefreshDictionaryList();
            DictStatusText.Text = $"已成功匯入 {count} 筆字典詞條。";
        }
        catch (Exception ex)
        {
            DictStatusText.Text = $"匯入失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Gist token save reports errors cleanly to status text.")]
    private async void OnSaveGistTokenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _controller.SaveGistTokenAsync(GistTokenPasswordBox.Password);
            RefreshGistSyncUi();
        }
        catch (Exception ex)
        {
            GistSyncStatusText.Text = $"儲存 GitHub Token 失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Gist ID update reports errors cleanly to status text.")]
    private async void OnGistIdLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingState)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(GistIdTextBox.Text) ? null : GistIdTextBox.Text.Trim();
        if (string.Equals(_controller.Settings.GistId, normalized, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _controller.UpdateSettingsAsync(_controller.Settings with { GistId = normalized });
            RefreshGistSyncUi();
        }
        catch (Exception ex)
        {
            GistSyncStatusText.Text = $"更新 Gist ID 失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Auto-sync toggle reports errors cleanly to status text.")]
    private async void OnGistAutoSyncToggled(object sender, RoutedEventArgs e)
    {
        if (_loadingState)
        {
            return;
        }

        try
        {
            bool enabled = GistAutoSyncCheckBox.IsChecked == true;
            await _controller.UpdateSettingsAsync(_controller.Settings with { GistSyncEnabled = enabled });
            RefreshGistSyncUi();
        }
        catch (Exception ex)
        {
            GistSyncStatusText.Text = $"更新自動同步設定失敗：{ex.Message}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Manual Sync Now handler isolates and surfaces any sync failure in status text.")]
    private async void OnSyncDictionaryNowClick(object sender, RoutedEventArgs e)
    {
        SyncDictionaryNowButton.IsEnabled = false;
        try
        {
            string? enteredToken = GistTokenPasswordBox.Password;
            string? storedToken = await _controller.GetGistTokenAsync();
            if (!string.IsNullOrWhiteSpace(enteredToken)
                && !string.Equals(enteredToken.Trim(), storedToken, StringComparison.Ordinal))
            {
                await _controller.SaveGistTokenAsync(enteredToken);
            }

            string? normalizedGistId = string.IsNullOrWhiteSpace(GistIdTextBox.Text) ? null : GistIdTextBox.Text.Trim();
            bool autoSyncEnabled = GistAutoSyncCheckBox.IsChecked == true;
            if (!string.Equals(_controller.Settings.GistId, normalizedGistId, StringComparison.Ordinal)
                || _controller.Settings.GistSyncEnabled != autoSyncEnabled)
            {
                await _controller.UpdateSettingsAsync(_controller.Settings with
                {
                    GistId = normalizedGistId,
                    GistSyncEnabled = autoSyncEnabled,
                });
            }

            DictionarySyncResult? result = await _controller.SyncDictionaryNowAsync(manual: true);
            RefreshDictionaryList();
            RefreshGistSyncUi();
            if (result is not null)
            {
                DictStatusText.Text = $"同步完成（目前共 {result.ActiveEntryCount} 筆啟用/有效詞條）。";
            }
        }
        catch (Exception ex)
        {
            GistSyncStatusText.Text = $"同步發生錯誤：{ex.Message}";
        }
        finally
        {
            SyncDictionaryNowButton.IsEnabled = !_controller.IsDictionarySyncing;
        }
    }

    private void OnRescanMicsClick(object sender, RoutedEventArgs e) => RefreshMicrophonesUi();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Launching Explorer is best-effort.")]
    private void OnOpenVaultFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_recordingsFolderPath);
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", _recordingsFolderPath)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "無法開啟資料夾", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool TryParseVirtualKey(string? raw, out int vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vk)
                && vk is > 0 and <= 0xFE;
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out vk)
            && vk is > 0 and <= 0xFE;
    }

    private sealed class DictionaryRowItem(DictionaryEntry entry)
    {
        public DictionaryEntry Entry { get; } = entry;
        public Guid Id => Entry.Id;
        public string Term => Entry.Term;
        public bool Enabled => Entry.Enabled;
        public string Note => string.IsNullOrWhiteSpace(Entry.Note) ? string.Empty : $"備註：{Entry.Note}";
        public string AliasesDisplay => Entry.Hints.Count > 0
            ? $"別名：{string.Join(", ", Entry.Hints)}"
            : "（無別名）";
    }
}
