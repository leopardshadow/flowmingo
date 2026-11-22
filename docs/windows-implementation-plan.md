# Flowmingo for Windows — 實作計畫（Implementation Plan）

本計畫承襲 [shared-spec/](../shared-spec/) 全部跨平台規格，以 **原生 C# / .NET 8 + WPF（Windows Presentation Foundation）** 打造與 macOS / Android 版一致體驗的 Flowmingo Windows MVP（支援 **Windows 10 1903+ / Windows 11**，同時發佈 **`win-x64`** 與 **`win-arm64`** 免安裝單檔可攜式 `.exe`）。

---

## 1. 已確認產品決策與跨平台對齊總表

| 維度 | Windows 對應實作 | 對齊 `shared-spec/` |
| :--- | :--- | :--- |
| **技術棧與分層** | 原生 **C# / .NET 8 + WPF**：純跨平台核心 `Flowmingo.Core`（可在 Linux / macOS / Windows 跑高速 TDD 與 200x 壓測）+ Windows 系統與 UI 層 `Flowmingo.Win` + 獨立無測試框架依賴 `Flowmingo.LiveE2E` CLI | 全平台三層架構對等 |
| **全域觸發快捷鍵** | Win32 低階鍵盤 Hook（`SetWindowsHookEx` `WH_KEYBOARD_LL`）：預設 **`Right Alt` (`VK_RMENU`) 單擊開關錄製**（`<= 0.45s` + 防組合鍵 + Pre-roll 環形緩衝防吃首字 + 自動抑制 Windows 選單列焦點搶奪與 AltGr 合成 `VK_LCONTROL` 干擾）；設定頁可一鍵切換 **`Right Ctrl` (`VK_RCONTROL`)** 或自訂鍵；錄音中按 `Esc` 觸發 2 秒分流取消 | `state-machine.md` §2.1–2.2 |
| **零遺失錄音存儲** | `WASAPI` 錄音（16kHz Mono 16-bit PCM）邊錄邊串流寫入崩潰安全 `.wav`（44-byte RIFF 佔位標頭 + 定期 `Flush(flushToDisk: true)`）+ SQLite WAL（`PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL`）+ 啟動 Crash Recovery（含崩潰截斷 WAV 標頭自動修復與孤兒 `.wav`/`.m4a`/`.caf` 救援） | `state-machine.md` §2.4 |
| **明確錄音狀態與 3 秒無聲警示** | 無焦點透明浮動 HUD（`WindowStyle=None` + `AllowsTransparency=True` + `Topmost=True` + Win32 `WS_EX_NOACTIVATE`），顯示紅點脈動、計時、24 柱動態音量波形、目前麥克風名稱；連續 **3 秒 `< -55 dBFS`** 立即轉琥珀色警示並提供快速切換輸入源 | `state-machine.md` §2.3 |
| **取消防呆（2 秒分流）** | 錄音中按 `Esc` 或點擊 HUD 取消鈕：`< 2.0 秒` 直接清理暫存檔與紀錄；`>= 2.0 秒` 安全封檔 `.wav` 標記為 `cancelledSaved`，保留於歷史紀錄並支援一鍵「轉成文字」 | `state-machine.md` §2.2 |
| **AI 引擎與雙軌輸出** | Single-Pass **Gemini Flash**（預設 `gemini-3.5-flash-lite`，支援 `gemini-3.6-flash`、`gemini-3.8-flash`、`gemini-4-hydrogen`、`gemini-2.5-flash-lite`），Structured JSON 一次回傳 `raw_transcript`、`polished_text`、`detected_languages`（自動處理 `thinkingLevel`/`thinkingBudget` 與過濾 `thought: true`） | `prompts/dictation-zh-tw-en.md` |
| **上傳前壓縮與安全替換** | 透過 Windows 內建 **Media Foundation**（`MediaFoundationEncoder.EncodeToAac`）將 `.wav` 壓縮為輕量 16kHz Mono AAC `.m4a`（先寫 `.tmp.m4a`）再上傳；DB 寫入 `completed` 後驗證 `.m4a > 0` 才安全替換移除舊 `.wav`（不依賴外部 ffmpeg） | `state-machine.md` §2.4 |
| **主動重試與背景補送** | `NetworkChange.NetworkAvailabilityChanged` 偵測 `offline -> online` 立即喚醒所有 `retryingScheduled` 項目 + 指數退避 `[2, 5, 15, 30, 60]` 秒；補送完成 DB-First 落盤並跳出可複製通知／輕量卡片，**絕不亂 `Ctrl+V` 貼上** | `state-machine.md` §2.5–2.6 |
| **無輸入框智慧複製彈窗** | 透過 Windows **UI Automation**（`AutomationElement.FocusedElement` + `ValuePattern` / `TextPattern` / `ControlType.Edit|Document`）與前景視窗（`GetForegroundWindow` + PID）比對：焦點在輸入框且前景未切換時，使用 Transient Clipboard 備份還原式 `Ctrl+V`（`SendInput`）；不在輸入框或 UIPI 權限受限時不盲貼，改彈「無輸入框結果卡片」（可切換潤飾／原稿、一鍵複製） | `state-machine.md` §2.6 |
| **歷史紀錄與刪除選項** | 系統匣常駐（NotifyIcon）開啟歷史紀錄視窗：搜尋、狀態篩選（全部 / 待重試 / 已取消 / 已完成）、潤飾／原稿雙軌對照一鍵複製、內建音檔回放、一鍵重試／轉文字、明確刪除選項（**刪除整筆紀錄與音檔** / **僅刪除音檔保留文字**）及批次清理 | `schemas/recording.schema.json` |
| **個人字典與安全金鑰** | 個人字典 CRUD（支援 `,` `，` `、` 分隔別名）+ JSON 匯入／匯出；Gemini API Key 以 Windows **DPAPI**（`ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`）加密儲存於 `%LOCALAPPDATA%\Flowmingo\` | `schemas/dictionary.schema.json` |
| **打包與 CI 發佈** | 單檔可攜式 Self-Contained `.exe`（免裝 .NET Runtime）同時提供 **`win-x64`** 與 **`win-arm64`**；GitHub Actions `windows-latest` CI 執行嚴格 Lint、全部測試，並於 `main` 自動發佈 `windows-preview` GitHub Release | 比照 Android Preview Release |

---

## 2. 專案目錄與模組架構（.NET 8 Solution）

```text
windows/
├── Flowmingo.sln                                  # .NET 8 Solution（Core + Core.Tests + Win + Win.Tests + LiveE2E）
├── Directory.Build.props                          # 嚴格編譯與 Analyzer（TreatWarningsAsErrors, Nullable, latest-all）
├── .editorconfig                                  # 嚴格 C# 程式碼風格與 dotnet format 規則
├── src/
│   ├── Flowmingo.Core/                            # 純跨平台 net8.0 核心（100% 對等 macOS FlowmingoCore / Android :core）
│   │   ├── Models/                                # RecordingRecord, DictionaryEntry, HudState, DeliveryEvent, ErrorKind, HotkeyTriggerKey
│   │   ├── Prompt/                                # PromptBuilder（完全對齊 shared-spec/prompts/dictation-zh-tw-en.md）
│   │   ├── Audio/                                 # SilentMicWatchdog, WavHeaderHelper（崩潰安全 44-byte WAV 寫入與修復）, PreRollRingBuffer
│   │   ├── Retry/                                 # ProactiveRetryPolicy（[2, 5, 15, 30, 60] 退避與錯誤分類）
│   │   ├── StateMachine/                          # HotkeyStateMachine（Right Alt / Right Ctrl / 自訂鍵 + AltGr 防護 + Esc）
│   │   ├── Provider/                              # ITranscriptionProvider, GeminiAudioProvider（gemini-3.5-flash-lite 預設）
│   │   ├── Storage/                               # IRecordingVault, SqliteRecordingVault（WAL + FULL + Crash Recovery + WAV 修復）
│   │   └── Coordinator/                           # DictationCoordinator + 抽象介面（零遺失 6 道鐵律、2s 取消分流、背景不覆蓋 HUD）
│   ├── Flowmingo.Win/                             # Windows WPF 原生桌面程式（net8.0-windows）
│   │   ├── App.xaml / App.xaml.cs                 # System Tray 常駐、單實例 Mutex、生命週期與開機啟動
│   │   ├── State/                                 # AppViewModel（整合 Coordinator、重試排程、設定持久化、UI 綁定）
│   │   ├── SystemServices/
│   │   │   ├── WinHotkeyManager.cs                # WH_KEYBOARD_LL Hook + 抑制 Alt 選單列激活 + AltGr 過濾
│   │   │   ├── WasapiAudioCaptureEngine.cs        # WASAPI 16kHz Mono PCM + Pre-roll + 串流寫盤 .wav + 麥克風列舉
│   │   │   ├── MediaFoundationAudioCompressor.cs  # Windows Media Foundation AAC .m4a 壓縮（零外部依賴）
│   │   │   ├── AudioPlaybackService.cs            # 歷史紀錄內建音檔播放（.wav / .m4a）
│   │   │   ├── UiAutomationFocusDetector.cs       # UI Automation 輸入框判斷 + 前景視窗 HWND/Process 快照
│   │   │   ├── WinTextInserter.cs                 # Transient Clipboard 備份還原 + SendInput Ctrl+V + UIPI 降級保護
│   │   │   ├── WinNetworkMonitor.cs               # NetworkAvailabilityChanged offline -> online 偵測
│   │   │   ├── DpapiApiKeyStore.cs                # DPAPI CurrentUser 加密儲存 API Key
│   │   │   ├── StartupRegistrationService.cs      # HKCU\...\Run 開機自動啟動開關
│   │   │   └── AppSettingsStore.cs                # 本機設定 JSON（模型、觸發鍵、偏好麥克風、開機啟動）
│   │   └── UI/
│   │       ├── FloatingHudWindow.xaml(.cs)        # WS_EX_NOACTIVATE 透明置頂 HUD（波形、計時、3 秒無聲警示、快速切麥）
│   │       ├── NoInputCopyWindow.xaml(.cs)        # 無輸入框／補轉錄結果複製卡片（潤飾／原稿切換、一鍵複製）
│   │       ├── HistoryWindow.xaml(.cs)            # 歷史紀錄、搜尋、狀態篩選、雙軌對照、播放、重試、單筆與批次刪除
│   │       └── SettingsWindow.xaml(.cs)           # 一般設定（API Key / 連線測試 / 模型 / 觸發鍵 / 開機啟動）+ 個人字典 CRUD + 權限狀態
│   └── Flowmingo.LiveE2E/                         # 獨立 CLI（零 xUnit 依賴）：合成語音 WAV → Gemini Live API → SQLite WAL
├── tests/
│   ├── Flowmingo.Core.Tests/                      # Layer 1：單元測試 + 故障注入 + 回歸 + 200 次零遺失 SQLite 壓力 E2E
│   └── Flowmingo.Win.Tests/                       # Layer 2：WAV 崩潰修復 + Pre-roll + Hook 狀態/抑制 + Compressor + ViewModel 全鏈路 E2E
└── scripts/
    ├── build-win.ps1                              # Windows 本機一鍵建置與打包單檔 .exe（win-x64 / win-arm64）
    ├── run-live-e2e.ps1                           # Windows PowerShell 實打 Gemini Live E2E
    └── run-live-e2e.sh                            # Linux / macOS 跨平台實打 Gemini Live E2E
```

---

## 3. Windows 專屬關鍵工程細節

1. **`Right Alt` 單擊不觸發視窗選單列與 AltGr 防呆**：
   - 在 Windows 上單獨按下並放開 `Alt` 鍵會向焦點視窗發送 `WM_SYSKEYUP` 激活選單列（例如記事本／瀏覽器的選單）。
   - `WinHotkeyManager` 於 `WH_KEYBOARD_LL` 攔截純 `Right Alt` 觸發時，在放開當下注入無害虛擬鍵（如未分配的 `0xE8` 標記鍵或吞掉獨立 `Right Alt` 事件），避免焦點跳離輸入框；同時偵測 AltGr 鍵盤版面產生的合成 `VK_LCONTROL` + `VK_RMENU` 配對（同時間戳記 / `LLKHF_EXTENDED` 判斷），確保既不破壞組合鍵也不誤觸。
2. **UIPI（系統管理員視窗）安全降級**：
   - 一般權限啟動（不強制彈出 UAC）。若使用者當前焦點位於提權視窗（如系統管理員終端機）導致 `SendInput` 無法送出 `Ctrl+V`，`WinTextInserter` 檢查目標進程提權狀態後主動回報無法直貼，由 `DictationCoordinator` 自動退回「複製結果卡片」，確保文字 100% 不遺失。
3. **零遺失崩潰安全 `.wav` 與 Media Foundation `.m4a` 安全替換**：
   - 開始錄音立即建立 `%LOCALAPPDATA%\Flowmingo\recordings\<uuid>.wav` 並寫入 44-byte RIFF/WAV 標頭；每次 WASAPI 音訊區塊到達即時寫入磁碟並週期性 `Flush(true)`。
   - 若遭遇強制結束或斷電，下次啟動的 `SqliteRecordingVault.RecoverOnStartupAsync()` 會掃描未完成紀錄與磁碟孤兒音檔，透過 `WavHeaderHelper.RepairHeaderIfNeeded()` 依實際磁碟位元組數修復 `RIFF` 與 `data` chunk 大小，確保每一秒錄音都可播放、可壓縮、可重送轉錄。
4. **無焦點浮動 HUD（`WS_EX_NOACTIVATE`）**：
   - 覆寫 `SourceInitialized` 為視窗加上 `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`，確保 HUD 出現或更新狀態（含無聲警示）時絕不搶走原本輸入框（LINE / Slack / VS Code / Chrome）的鍵盤焦點。

---

## 4. 嚴格 TDD 與驗證里程碑

- **Commit 1**：建立 `docs/windows-implementation-plan.md` 並更新 `README.md`。
- **Phase 1（Core TDD Subagent）**：建立 `Flowmingo.sln`、`Directory.Build.props`、`.editorconfig` 與 `Flowmingo.Core.Tests` → 確認測試 **Red** → 實作 `Flowmingo.Core` 至 **100% Green**（含真實 SQLite WAL + 崩潰修復 + 200 次零遺失壓力 E2E）與嚴格 Analyzer / `dotnet format` 零警告。
- **Phase 2（Windows System, WPF UI & E2E Subagent）**：先為 Layer 2（`Flowmingo.Win.Tests`）撰寫失敗測試確認 **Red** → 實作 `Flowmingo.Win`（System Services + WPF UI）、`Flowmingo.LiveE2E`（Layer 3）與 `windows/scripts/` 腳本至 **Green**。
- **Phase 3（Independent Code Reviewer Subagent & Windows CI）**：獨立審查零遺失邊界、Win32 Hook / UIPI / COM / 執行緒安全與規格對齊直到 `APPROVE`；接入 `.github/workflows/ci.yml` 的 Windows CI（`windows-latest`：嚴格 Lint + 全部測試 + `win-x64` & `win-arm64` 單檔打包 + `windows-preview` GitHub Release）並驗證全平台 CI 全綠。
