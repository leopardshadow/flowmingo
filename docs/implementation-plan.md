# Flowmingo for macOS — 實作計畫（定案版）

本計畫鎖定 **macOS（Apple Silicon，macOS 15+ / 實機環境 macOS 26.5.2）原生 Swift / SwiftUI MVP**。
四大核心支柱：**極致速度與中英夾雜書面整理**、**零遺失錄音 + 主動重試引擎**、**明確錄音狀態與無聲防呆**，以及 **`Right Option (⌥)` 單擊開關錄製**。

---

## 1. 已確認產品規格總表（Confirmed Decisions）

| 項目 | 確認決策 |
| :--- | :--- |
| **定位與跨平台** | 個人自用 MVP，架構預留未來多裝置同步、Android 與 Windows 擴充（`shared-spec/` + `FlowmingoCore` 分層）。 |
| **技術棧 & 建置** | 原生 **Swift / SwiftUI** + **Swift Package Manager（`Package.swift`）** + 本地 `.app` 打包腳本（只需 Command Line Tools 或 Xcode 皆可一鍵編譯運行）。 |
| **AI 引擎（MVP）** | **Gemini Flash Single-Pass 多模態直出**（Structured JSON Output 一次回傳 `raw_transcript` 與 `polished_text`）；Provider 層抽離以便未來擴充 Groq / 本機模型。 |
| **觸發按鍵** | `Right Option (⌥)` 單擊開始錄製、再單擊結束錄製（防組合鍵誤觸 + Pre-roll 不吃字緩衝）。 |
| **錄音視覺回饋** | 清楚的「錄音中」浮動 HUD、即時動態音量波形、顯示目前麥克風名稱、**連續 3 秒無聲立即警示**。 |
| **無輸入框處理** | 偵測游標不在可輸入框時，**不盲貼**，改彈出輕量結果視窗顯示文字並提供一鍵「複製」按鈕（同時已寫入歷史紀錄）。 |
| **失敗與主動重試** | 明確告知錯誤原因 + **背景自動指數退避重試 + 斷網恢復立刻自動重試**；補轉錄成功後寫入歷史紀錄並通知複製，**不亂 `Cmd+V` 貼上**。 |
| **按 `Esc` 取消規則** | 錄音 `< 2 秒` 直接忽略；錄音 `>= 2 秒` 保留音檔並出現在歷史紀錄（標記「已取消」），點一下即可轉成文字。 |
| **音檔儲存與刪除** | 錄音邊寫入 `.caf`；轉錄成功後壓縮轉存輕量 `.m4a` 並驗證完整後再刪 `.caf`，永久保留（失敗項保留原檔）；提供**單筆刪除（刪整筆 / 僅刪音檔）與批次清理選項**。 |
| **繁中 + 英文格式** | **中英文之間加半形空白**（如 `使用 Swift 開發`）、**全形中文標點**（`，。？！`）、**精煉的書面整理**（去贅字、修口誤、適度自動條列/分段）。 |
| **歷史紀錄內容** | 同時保存並顯示 **「潤飾後文字」與「原始逐字稿」對照**，支援搜尋、單擊複製、音檔回放、一鍵重試、手動刪除。 |

---

## 2. AI 引擎與額度策略（Google AI Pro / Gemini API）

- **開發與日常額度**：
  - 開發階段可先使用 Google AI Studio `Free tier` API Key 驗證端到端流程。
  - 日常主力建議於 Google AI Studio 領取 **Google AI Pro 主訂閱帳號內含的每月 Google Cloud / Gemini API Credits**，升級專案為 Paid Tier 並優先扣除免費額度（享較高 Rate Limit 與不訓練使用者資料的隱私條款）。
- **Single-Pass Gemini Flash 優勢**：
  - 單次 API 請求直接吃壓縮音檔（16kHz Mono `.m4a`）+ System Prompt + 個人字典，透過 Structured JSON Output 同時輸出 `raw_transcript`、`polished_text`、`detected_languages`。
  - 避免兩階段 ASR 聽錯中英專有名詞後無法救回的問題，且減少一次網路往返延遲。
- **可擴充性**：核心層定義 `TranscriptionProvider` Protocol，未來可無痛新增 Groq Whisper、OpenAI 或 Apple Silicon 本地離線模型（WhisperKit / SpeechAnalyzer / SenseVoice）。

---

## 3. 系統架構與目錄規劃

```text
flowmingo/
├── docs/
│   └── implementation-plan.md          # 本實作計畫
├── shared-spec/                        # 跨平台共用規格（未來 Android / Windows 共用）
│   ├── prompts/
│   │   └── dictation-zh-tw-en.md       # System Prompt 模板與 Structured JSON 契約
│   ├── schemas/
│   │   ├── recording.schema.json       # 錄音歷史紀錄 JSON Schema
│   │   └── dictionary.schema.json      # 個人字典 JSON Schema
│   └── state-machine.md                # 零遺失狀態機、重試排程與互動契約
└── macos/
    ├── Package.swift                   # SwiftPM 專案（FlowmingoCore + FlowmingoMac + Tests）
    ├── .swiftlint.yml                  # 嚴格 SwiftLint 規則
    ├── Sources/
    │   ├── FlowmingoCore/              # 純 Swift 核心：狀態機、Vault、重試排程、Gemini Client、字典、Prompt 組裝
    │   └── FlowmingoMac/               # macOS App：SwiftUI、NSPanel HUD、CGEventTap、AVAudioEngine、AX Focus、Keychain
    ├── Tests/
    │   └── FlowmingoCoreTests/         # TDD 單元與故障注入測試
    └── scripts/
        └── build-app.sh                # 一鍵編譯與封裝 Flowmingo.app
```

---

## 4. P0 核心保障設計

詳細契約請見 [../shared-spec/state-machine.md](../shared-spec/state-machine.md)。

1. **明確錄音視覺化與 3 秒無聲警示**：`NSPanel`（`.nonactivatingPanel`）即時顯示紅點脈動、計時、30fps 音量波形條、目前麥克風名稱；連續 3 秒 RMS 低於靜音門檻立即顯示琥珀色無聲警示與快速切換麥克風入口。
2. **Write-Ahead 零遺失存檔**：開始錄音即串流寫入線性 PCM `.caf`（崩潰仍可讀）並落盤持久化 Metadata（WAL / 原子寫入）。
3. **`Esc` 2 秒分流**：`< 2.0s` 誤觸直接清理；`>= 2.0s` 保留音檔進入歷史紀錄（`cancelledSaved`），一鍵可補轉成文字。
4. **主動重試引擎（ProactiveRetryScheduler）**：失敗即主動回報 HUD 與錯誤分類，指數退避（`2s → 5s → 15s → 30s → 60s`）+ 網路恢復自動補送；補送完成存歷史紀錄並彈通知複製，不盲目 `Cmd+V`。
5. **啟動 Crash Recovery**：每次啟動掃描未完成紀錄與磁碟孤兒音檔，自動救回入庫並排入重試。
6. **無輸入框智慧複製彈窗**：透過 Accessibility API 檢查游標是否位於可輸入元件；在輸入框內則 Transient Clipboard 無痕貼上並還原原剪貼簿，否則彈出輕量複製卡片。
7. **安全轉存與手動刪除**：轉錄完成後才將 `.caf` 轉存 `.m4a` 並驗證完整才刪 `.caf`；歷史紀錄提供單筆刪除（刪整筆或僅刪音檔）及批次清理功能。

---

## 5. 分階段實作里程碑（TDD 驅動）

- **Commit 1**：建立 `docs/implementation-plan.md` 與 `shared-spec/` 完整規格。
- **Phase 1（TDD Core）**：先撰寫 `FlowmingoCoreTests`（狀態機、零遺失存檔、Crash Recovery、主動重試排程、無聲偵測、Esc 2 秒分流、個人字典與 Prompt 組裝、Gemini Structured Output 解析），再實作 `FlowmingoCore` 讓測試全綠並通過 Lint。
- **Phase 2（macOS System & UI）**：實作 `FlowmingoMac`（`HotkeyManager`、`AudioCaptureEngine`、`FocusDetector`、`TextInserter`、`KeychainStore`、`FloatingHUDPanel`、`NoInputResultPanel`、`HistoryWindow`、`SettingsAndDictionaryView`、`OnboardingView`）與 `scripts/build-app.sh`。
- **Phase 3（Verification & Review）**：全專案測試與 SwiftLint 嚴格檢查通過 + 獨立 Reviewer Subagent 審查修正 + CI workflow 設定。
