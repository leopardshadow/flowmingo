# Flowmingo

AI 語音輸入與書面整理工具（類 Typeless 體驗），優先打造 **macOS（Apple Silicon）原生版本**，並預留跨平台規格以逐步擴展至 Android 與 Windows。

## 核心特色（macOS MVP）

- **`Right Option (⌥)` 單擊開關錄製**：按一下開始、再按一下結束，具備組合鍵防誤觸與 Pre-roll 首字不裁切緩衝。
- **零遺失錄音保證（Zero Audio Loss）**：邊錄邊寫入 `.caf` 音檔 + SQLite WAL 交易保護 + 啟動 Crash Recovery，即使斷網、API 異常或程式崩潰也不會遺失任何錄音。
- **主動重試引擎**：網路中斷或 API 暫時錯誤時即時告知原因，並自動指數退避重試與斷網恢復補送。
- **明確錄音狀態與無聲警示**：浮動 HUD 顯示紅點、即時音量波形、目前麥克風名稱，連續 3 秒偵測不到聲音立刻警示。
- **智慧貼上與無輸入框複製卡片**：游標在輸入框時自動無痕貼上並還原原剪貼簿；不在輸入框時彈出輕量卡片一鍵複製。
- **繁體中文 + 英文夾雜精煉整理**：中英自動加半形空白、全形中文標點、去除贅字與口誤自改，並在歷史紀錄同時保留「潤飾後文字」與「原始逐字稿」對照。

## 文件與規格

- 實作計畫：[docs/implementation-plan.md](docs/implementation-plan.md)
- 跨平台共用規格（`shared-spec/`）：
  - [shared-spec/state-machine.md](shared-spec/state-machine.md) — 零遺失狀態機、重試排程與互動契約
  - [shared-spec/prompts/dictation-zh-tw-en.md](shared-spec/prompts/dictation-zh-tw-en.md) — AI 潤飾 Prompt 與雙軌 JSON 輸出規格
  - [shared-spec/schemas/recording.schema.json](shared-spec/schemas/recording.schema.json) — 錄音與歷史紀錄資料結構
  - [shared-spec/schemas/dictionary.schema.json](shared-spec/schemas/dictionary.schema.json) — 個人字典資料結構

## macOS 建置與執行（Apple Silicon / macOS 15+）

只需要 **Xcode Command Line Tools**（`xcode-select --install`）或完整 **Xcode** 即可編譯與打包，不需手動設定 `.xcodeproj`。

### 1. 一鍵打包並啟動 `Flowmingo.app`

```bash
./macos/scripts/build-app.sh
open macos/build/Flowmingo.app
```

### 2. 初次設定

1. 點擊選單列麥克風圖示 → **設定與個人字典...**
2. 在 **一般設定** 填入 Gemini API Key（將加密儲存於 macOS Keychain）並點擊 **測試連線**。
3. 在 **權限與引導** 授予 **麥克風**、**輔助使用（Accessibility）** 與 **輸入監控（Input Monitoring）** 權限。
4. 單擊 **Right Option (`⌥`)** 開始錄音，再單擊一次結束並自動整理貼上（錄音中按 `Esc` 取消）。

### 3. 開發測試與 Lint

```bash
cd macos
swift test
swiftlint lint --strict --no-cache --config .swiftlint.yml
```

## E2E 測試與實機驗證

Flowmingo 具備三層端對端（E2E）測試架構，會在每次 `swift test` 與 GitHub Actions `macos-15` CI 自動驗證：

1. **Layer 1 — 跨平台 Core 全鏈路 E2E**（`FlowmingoCoreTests/EndToEndPipelineTests.swift`）：串聯真實 `SQLiteRecordingVault`、`PromptBuilder`、`GeminiAudioProvider`、`DictationCoordinator`、`HotkeyStateMachine`、`SilentMicWatchdog` 與 `ProactiveRetryPolicy`，涵蓋個人字典、Gemini 2.5 Flash `thought` 過濾、跨重啟 Crash Recovery 及 200 次混合壓力零遺失驗證。
2. **Layer 2 — macOS 系統層 E2E**（`FlowmingoMacTests/`）：於 macOS 實機／CI 執行真實 `AVAudioFile` 16kHz PCM `.caf` 合成、`MacAudioCompressor` AAC `.m4a` 轉檔驗證、安全音檔替換與 `PreRollRingBuffer` 測試。
3. **Layer 3 — 真實語音 + Live Gemini API 實機煙霧測試**（`LiveGeminiE2ETests.swift`）：在未設定 `GEMINI_API_KEY` 時自動 `XCTSkip`（保持 CI 全綠）；於本機 Mac 執行下列指令即可透過 `/usr/bin/say`（或自訂音檔）跑完整真實 API 流程：

```bash
GEMINI_API_KEY="你的_GEMINI_API_KEY" ./macos/scripts/run-live-e2e.sh

# 選用：改用自己的錄音檔或指定模型
GEMINI_API_KEY="你的_GEMINI_API_KEY" \
  FLOWMINGO_E2E_AUDIO="/path/to/sample.caf" \
  GEMINI_MODEL="gemini-2.5-flash" \
  ./macos/scripts/run-live-e2e.sh
```

### App 圖示（`AppIcon.icns`）自動封裝

待正式 Logo 定案後，只需將 `1024×1024` 的 PNG 放置於 `macos/Resources/AppIcon.png`，再執行 `./macos/scripts/build-app.sh`，腳本即會透過 `sips` 與 `iconutil` 自動產生 `AppIcon.icns` 並寫入 `Info.plist`（尚未放置時會安全略過，不影響建置）。