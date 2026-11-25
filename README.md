# Flowmingo

AI 語音輸入與書面整理工具（類 Typeless 體驗），以**零遺失錄音（Zero Audio Loss）**、**極速準確的中英夾雜書面整理**與**跨平台一致規格**為核心，依序支援 **macOS → Android → Windows**。

---

## 平台進度總覽

| 平台 | 狀態 | 技術棧 | 實作計畫 |
| :--- | :---: | :--- | :--- |
| **macOS（Apple Silicon, 15+）** | 已完成 MVP + CI 全綠 | 原生 Swift 6 / SwiftUI / CoreAudio / SQLite WAL | [docs/implementation-plan.md](docs/implementation-plan.md) |
| **Android（API 26+）** | 已完成 MVP | 原生 Kotlin / Jetpack Compose / Voice IME / SQLite WAL | [docs/android-implementation-plan.md](docs/android-implementation-plan.md) |
| **Windows（10 1903+ / 11, x64 & ARM64）** | 已完成 MVP | 原生 C# / .NET 8 / WPF / WASAPI / SQLite WAL | [docs/windows-implementation-plan.md](docs/windows-implementation-plan.md) |

---

## 核心特性（全平台共用規格）

- **零遺失錄音保證（Zero Audio Loss）**：邊錄邊串流寫入崩潰安全音檔 + SQLite WAL（`synchronous = FULL`）交易保護 + 啟動 Crash Recovery 與孤兒音檔救援，即使斷網、API 異常或 App 強制中止也不遺失任何錄音。
- **明確錄音狀態與 3 秒無聲警示**：錄音中即時顯示紅點、計時、動態音量波形與目前麥克風名稱；連續 3 秒低於 `-55 dBFS` 立即警告並提供快速切換輸入源。
- **主動重試引擎**：斷網、Timeout、HTTP 429/5xx 時明確回報狀態，背景指數退避（`2s → 5s → 15s → 30s → 60s`）+ 網路恢復自動補送；補送完成寫入歷史紀錄並通知複製，**絕不亂自動貼上**。
- **取消防呆（2 秒分流）**：錄音 `< 2 秒` 取消視為誤觸自動清理；`>= 2 秒` 取消自動保留音檔入歷史紀錄，隨時一鍵「轉成文字」。
- **繁體中文 + 英文夾雜精煉整理**：Single-Pass Gemini 多模態直出（預設 `gemini-3.5-flash-lite`），中英自動加半形空白、全形中文標點、去除贅字與口誤自改，並在歷史紀錄同時保留 **「潤飾後文字」與「原始逐字稿」對照**，支援搜尋、播放、重試與手動刪除（僅刪音檔或刪整筆）。
- **跨平台個人字典自動同步（Private GitHub Gist）**：macOS / Windows / Android 共用同一個 Secret Gist（`flowmingo-dictionary.json`），支援啟動自動同步、**每 5 分鐘批次自動同步**（連續新增多個詞條合併為單次 `PATCH`、無異動以 `ETag 304` 輕量檢查）、設定頁「立即同步」按鈕、自動尋找／建立 Secret Gist 與軟刪除 Tombstone 防復活（詳見 [shared-spec/dictionary-sync.md](shared-spec/dictionary-sync.md)）。

---

## 專案結構與跨平台共用規格

```text
flowmingo/
├── docs/
│   ├── implementation-plan.md          # macOS 實作計畫
│   ├── android-implementation-plan.md  # Android 實作計畫
│   ├── windows-implementation-plan.md  # Windows 實作計畫
│   └── dictionary-sync-plan.md         # 跨平台個人字典 Gist 同步計畫
├── shared-spec/                        # 跨平台單一事實來源（macOS / Android / Windows 共用）
│   ├── prompts/dictation-zh-tw-en.md   # System Prompt 與 Structured JSON Output 契約
│   ├── schemas/recording.schema.json   # 錄音歷史紀錄 JSON Schema
│   ├── schemas/dictionary.schema.json  # 個人字典 JSON Schema（含 deletedAt Tombstone）
│   ├── dictionary-sync.md              # 跨平台 Private GitHub Gist 同步契約
│   └── state-machine.md                # 零遺失狀態機、重試排程與互動契約
├── macos/                              # macOS 原生 SwiftPM 專案（FlowmingoCore / FlowmingoMacKit / FlowmingoMac / FlowmingoLiveE2E）
├── android/                            # Android 原生 Gradle 專案（:core / :app）
└── windows/                            # Windows 原生 .NET 8 WPF 專案（Flowmingo.Core / Flowmingo.Win / Flowmingo.LiveE2E）
```

---

## macOS 快速上手（Apple Silicon / macOS 15+）

只需安裝 **Apple Command Line Tools**（`xcode-select --install`），**不需安裝完整版 Xcode** 即可編譯打包與執行實機 E2E。

### 1. 一鍵編譯、安裝至 `/Applications` 並啟動 `Flowmingo.app`

```zsh
./macos/scripts/install-app.sh
```

> 會自動完成 Release 編譯打包、安全關閉舊行程、安裝至 `/Applications/Flowmingo.app`、處理 ad-hoc 簽章權限重置並重新啟動（若 Keychain 已有 `Flowmingo Dev` 自簽程式碼簽名憑證會自動採用並免重設權限；若僅需打包不安裝可跑 `./macos/scripts/build-app.sh`）。  
> 啟動後為 Menu Bar 常駐程式（Dock 不會出現圖示），請點**螢幕右上角選單列的麥克風圖示**開啟選單。

### 2. 初次設定

1. 點選單列圖示 → **設定與個人字典...**
2. **一般設定**：填入 Gemini API Key（安全儲存於 macOS Keychain；新專案預設 `gemini-3.5-flash-lite`）並點 **測試連線**。
3. **權限與引導**：開啟 **麥克風**、**輔助使用（Accessibility）**、**輸入監控（Input Monitoring）**，完成後從選單列結束並重開一次 App。
4. 在任何 App 單擊 **`Right Option (⌥)`** 開始錄音，再單擊一次結束並自動整理貼上（不在輸入框時會彈出複製卡片；錄音中按 `Esc` 取消）。

### 3. 免 Xcode 實機 Gemini E2E 冒煙測試

透過獨立 CLI `FlowmingoLiveE2E`（零 `XCTest` 依賴），用 `/usr/bin/say` 合成真實語音 `.caf` → `MacAudioCompressor` 壓成 `.m4a` → 真打 Gemini API → 寫入 SQLite 並回報耗時與雙軌結果：

```zsh
GEMINI_API_KEY="你的_GEMINI_API_KEY" ./macos/scripts/run-live-e2e.sh

# 選用：指定自訂錄音檔或切換模型
GEMINI_API_KEY="你的_GEMINI_API_KEY" \
  FLOWMINGO_E2E_AUDIO="/path/to/sample.caf" \
  GEMINI_MODEL="gemini-3.8-flash" \
  ./macos/scripts/run-live-e2e.sh
```

### 4. 完整開發測試、Lint 與自訂 Logo

```zsh
# 單元 + 全鏈路 E2E 測試（需完整 Xcode 或 Linux Swift 6）
cd macos && swift test
swiftlint lint --strict --no-cache --config .swiftlint.yml
```

- **App 圖示（`AppIcon.icns`）自動封裝**：將 `1024×1024` 的 PNG 放於 `macos/Resources/AppIcon.png`，重跑 `./macos/scripts/build-app.sh` 即會透過 `sips` + `iconutil` 自動打包 `AppIcon.icns`。

---

## Android 快速上手（API 26+ / Android 8.0+）

詳細架構與零遺失設計見 [docs/android-implementation-plan.md](docs/android-implementation-plan.md)。

### 1. 一鍵編譯 Debug APK 並透過 `adb` 安裝

```bash
./android/scripts/build-apk.sh
adb install -r android/app/build/outputs/apk/debug/app-debug.apk
```

安裝完成後開啟 Flowmingo App：
1. 至 **設定與權限** 填入 Gemini API Key（以 Android Keystore AES-256-GCM 加密儲存）並點 **測試連線**。
2. 授予 **麥克風** 與 **通知** 權限，點 **啟用語音鍵盤** 開啟「Flowmingo 語音輸入」。
3. 在 LINE / Slack / Gmail / Chrome 任一輸入框點選鍵盤切換鈕切至 **Flowmingo 語音輸入**，單擊錄音鍵開始、再單擊結束即可自動整理並輸入文字。

### 2. 免手機實打真實 Gemini API 冒煙測試（Live E2E）

直接透過 `:core:runLiveE2E` 在本機 JVM 驗證真實錄音檔 / 合成 WAV → Gemini API → SQLite WAL 全鏈路（不需連接 Android 手機）：

```bash
GEMINI_API_KEY="你的_GEMINI_API_KEY" ./android/scripts/run-live-e2e.sh

# 選用：指定自訂 .wav/.m4a 音檔或切換模型
GEMINI_API_KEY="你的_GEMINI_API_KEY" \
  FLOWMINGO_E2E_AUDIO="/path/to/sample.wav" \
  GEMINI_MODEL="gemini-3.8-flash" \
  ./android/scripts/run-live-e2e.sh
```

### 3. 完整單元測試、Robolectric E2E、APK 打包與 Lint

```bash
cd android
./gradlew ktlintCheck
./gradlew :core:test
./gradlew :app:testDebugUnitTest :app:assembleDebug :app:lintDebug
```

---

## Windows 快速上手（Windows 10 1903+ / Windows 11，x64 & ARM64）

詳細架構與零遺失設計見 [docs/windows-implementation-plan.md](docs/windows-implementation-plan.md)。

### 1. 直接下載免安裝單檔版，或本機一鍵打包 `.exe`

可直接從 GitHub Releases 的 **`windows-preview`** 下載 `Flowmingo-win-x64.exe`（一般 PC）或 `Flowmingo-win-arm64.exe`（ARM Windows / Apple Silicon 虛擬機）雙擊即用，免安裝 .NET Runtime；或於本機 PowerShell 一鍵建置：

```powershell
# 預設建置 win-x64 單檔可攜式執行檔（輸出於 windows\dist\win-x64\Flowmingo.exe）
.\windows\scripts\build-win.ps1

# 或同時打包 win-x64 與 win-arm64
.\windows\scripts\build-win.ps1 -All
```

> 啟動後常駐於螢幕右下角**系統匣（System Tray）**，左鍵或右鍵點擊紅鶴麥克風圖示即可開啟與 macOS 相同的狀態選單。

### 2. 初次設定

1. 點擊系統匣圖示 → **設定與個人字典...**
2. **一般設定**：填入 Gemini API Key（以 Windows DPAPI 目前使用者加密儲存；預設 `gemini-3.5-flash-lite`）並點 **測試連線**。
3. 預設在任何 App 單擊 **`Right Alt`** 開始錄音、再單擊結束並自動整理貼上（設定頁可切換為 **`Right Ctrl`** 或自訂鍵；錄音中按 `Esc` 觸發 2 秒取消分流；游標不在輸入框或處於系統管理員視窗時會安全彈出複製卡片）。

### 3. 實打真實 Gemini API 冒煙測試（Live E2E）

透過獨立零測試框架依賴的 `Flowmingo.LiveE2E` CLI 驗證 合成 WAV / 自訂音檔 → Gemini API → SQLite WAL 全鏈路：

```powershell
$env:GEMINI_API_KEY = "你的_GEMINI_API_KEY"
.\windows\scripts\run-live-e2e.ps1
```

（在 macOS / Linux 亦可執行 `GEMINI_API_KEY="你的_GEMINI_API_KEY" ./windows/scripts/run-live-e2e.sh`）

### 4. 完整三層測試與嚴格 Lint / Analyzer

```powershell
cd windows
dotnet format Flowmingo.sln --verify-no-changes
dotnet build Flowmingo.sln --configuration Release
dotnet test Flowmingo.sln --configuration Release --no-build
```