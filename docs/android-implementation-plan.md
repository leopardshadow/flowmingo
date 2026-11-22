# Flowmingo for Android — 實作計畫（Implementation Plan）

本計畫承襲 [shared-spec/](../shared-spec/) 全部跨平台規格，以 **原生 Kotlin + Jetpack Compose + Android Voice IME（系統輸入法鍵盤）** 打造與 macOS 版一致體驗的 Flowmingo Android MVP（`minSdk = 26`、`targetSdk = 35`）。

---

## 1. 產品體驗與 macOS 規格對齊總表

| 維度 | Android 對應實作 | 對齊 `shared-spec/` |
| :--- | :--- | :--- |
| **全域語音輸入入口** | **Android Voice IME（`FlowmingoInputMethodService`）**，如 Typeless Android：在 LINE / Slack / Gmail / Chrome / Notes 任一輸入框切到 Flowmingo 鍵盤，單擊麥克風鍵開始、再單擊結束；同時支援 App 內快速錄音 | `state-machine.md` §1–2 |
| **零遺失錄音存儲** | `AudioRecord` 16kHz Mono 16-bit PCM 邊錄邊串流寫入崩潰安全 `.wav`（或 `.pcm` + 即時補標頭）+ SQLite WAL（`PRAGMA synchronous = FULL`）+ 啟動 Crash Recovery 與孤兒音檔救援 | `state-machine.md` §2.4 |
| **明確錄音狀態與無聲防呆** | IME 鍵盤與 App 錄音列即時顯示紅色脈動指示燈、計時、24 柱動態波形、目前麥克風/音訊來源名稱；連續 **3 秒 `< -55 dBFS`** 顯示琥珀色無聲警示與切換輸入源按鈕 | `state-machine.md` §2.3 |
| **取消防呆（2 秒分流）** | 錄音 `< 2.0 秒` 點取消直接清理；`>= 2.0 秒` 點取消保留音檔標記為 `cancelledSaved`，出現在歷史紀錄一鍵「轉成文字」 | `state-machine.md` §2.2 |
| **AI 引擎與雙軌輸出** | Single-Pass **Gemini Flash**（預設 `gemini-3.5-flash-lite`，支援 `3.6-flash` / `3.8-flash` / `4-hydrogen` / `2.5-flash-lite`），Structured JSON 一次回傳 `raw_transcript`、`polished_text`、`detected_languages` | `prompts/dictation-zh-tw-en.md` |
| **上傳前壓縮與安全替換** | 透過 `MediaCodec` + `MediaMuxer` 將 `.wav` 壓縮為輕量 16kHz Mono AAC `.m4a`（暫存 `.tmp.m4a`）再上傳；DB 寫入 `completed` 後驗證 `.m4a > 0` 才安全替換刪除原檔 | `state-machine.md` §2.4 |
| **主動重試與背景補送** | `ConnectivityManager.NetworkCallback` 偵測 `offline -> online` 立刻觸發補送 + 指數退避 `[2, 5, 15, 30, 60]` + `WorkManager` 保底；補送完成寫入歷史紀錄並發送可一鍵複製的系統通知，**絕不亂 `commitText`** | `state-machine.md` §2.5–2.6 |
| **無輸入框處理** | 若 `currentInputConnection == null`（或焦點已切換／使用者在 App 內錄音），改顯示結果複製卡片／通知提供一鍵複製（同時已存入歷史紀錄） | `state-machine.md` §2.6 |
| **歷史紀錄與刪除選項** | 搜尋、狀態篩選（全部 / 待重試 / 已取消 / 已完成）、潤飾/原稿雙軌對照一鍵複製、內建音檔播放、一鍵重試/轉文字、明確刪除選項（僅刪音檔保留文字 / 刪除整筆紀錄與音檔） | `schemas/recording.schema.json` |
| **個人字典與安全金鑰** | 個人字典 CRUD（支援 `,` `，` `、` 分隔別名）+ JSON 匯入/匯出；API Key 以 Android Keystore AES-GCM 加密儲存 | `schemas/dictionary.schema.json` |

---

## 2. 模組架構（Gradle Kotlin DSL 多模組）

```text
android/
├── build.gradle.kts                    # 根專案設定（Kotlin 2.0.21, AGP 8.7.3, ktlint）
├── settings.gradle.kts                 # :core + :app
├── gradle.properties                   # JVM / AndroidX / Compose 最佳化設定
├── gradlew / gradlew.bat / gradle/     # Gradle 8.11.1 Wrapper
├── core/                               # 純 Kotlin JVM 模組（與 macOS FlowmingoCore 100% 對等，快速跑 TDD 與壓測）
│   └── src/
│       ├── main/kotlin/com/flowmingo/core/
│       │   ├── model/                  # RecordingRecord, DictionaryEntry, HUDState, DeliveryEvent, ErrorKind
│       │   ├── prompt/                 # PromptBuilder（對齊 shared-spec/prompts/dictation-zh-tw-en.md）
│       │   ├── audio/                  # SilentMicWatchdog（RMS dBFS、波形正規化、3 秒無聲偵測）
│       │   ├── retry/                  # ProactiveRetryPolicy（[2, 5, 15, 30, 60] 退避、錯誤分類）
│       │   ├── provider/               # GeminiAudioProvider（thinkingLevel/thinkingBudget、thought 過濾、HTTP 錯誤映射）
│       │   ├── storage/                # RecordingVault 介面 + JdbcSQLiteRecordingVault（WAL + FULL + Crash Recovery）
│       │   └── coordinator/            # DictationCoordinator（零遺失狀態機、Esc/Cancel 2s 分流、背景不覆蓋 HUD）
│       └── test/kotlin/com/flowmingo/core/
│           ├── SilentMicWatchdogTest.kt
│           ├── PromptBuilderTest.kt
│           ├── ProactiveRetryPolicyTest.kt
│           ├── GeminiAudioProviderTest.kt
│           ├── SQLiteRecordingVaultTest.kt
│           ├── DictationCoordinatorTest.kt
│           ├── DictationCoordinatorFaultTest.kt
│           └── EndToEndPipelineTest.kt # 真實 SQLite + 磁碟 + 跨重啟救援 + 200 次零遺失壓力 E2E
├── app/                                # Android 原生 App（minSdk 26, targetSdk 35, Jetpack Compose）
│   └── src/
│       ├── main/
│       │   ├── AndroidManifest.xml     # RECORD_AUDIO, FOREGROUND_SERVICE_MICROPHONE, POST_NOTIFICATIONS, IME Service
│       │   ├── res/xml/method.xml      # Android InputMethodService 宣告
│       │   └── kotlin/com/flowmingo/android/
│       │       ├── data/               # AndroidSQLiteRecordingVault, KeystoreApiKeyStore, OkHttpClientAdapter
│       │       ├── audio/              # AndroidAudioCaptureEngine (AudioRecord+WAV), AndroidAudioCompressor (MediaCodec AAC), AudioPlaybackManager
│       │       ├── service/            # FlowmingoRecordingService (Foreground), NetworkConnectivityMonitor, RetryScheduler
│       │       ├── ime/                # FlowmingoInputMethodService + VoiceKeyboardView（單擊錄製、波形、無聲警示、取消、切回鍵盤）
│       │       └── ui/                 # MainActivity, AppViewModel, HistoryScreen, DictionaryScreen, SettingsScreen, CopyResultDialog
│       └── test/kotlin/com/flowmingo/android/
│           └── AndroidWavAndFlowE2ETest.kt # 實測 WAV 標頭修補（崩潰救援）與 Android App 流程測試
└── scripts/
    ├── build-apk.sh                    # 一鍵編譯 Debug APK
    └── run-live-e2e.sh                 # 本機實打真實 Gemini API 冒煙測試
```

---

## 3. Android 關鍵技術與零遺失細節

1. **崩潰安全 `.wav` 串流寫盤**：
   - 錄音開始立即在 `filesDir/recordings/<uuid>.wav` 寫入 44-byte RIFF/WAV 佔位標頭並以 `FileOutputStream` 持續追加 16kHz Mono 16-bit PCM；每段定期 `channel.force(false)` 落盤。
   - 正常結束時回寫精確 `data` 與 `RIFF` 長度；若 App 在錄音途中崩潰（`kill -9`），下次啟動的 **Crash Recovery** 會自動依實際檔案大小修復 44-byte WAV 標頭，確保已錄下的每一秒都能正常壓縮、轉錄與播放！
2. **Android 14/15 前景錄音合規**：
   - `FlowmingoRecordingService` 宣告 `android:foregroundServiceType="microphone"`，搭配持久錄音通知，避免長錄音在背景或切換 App 時被系統殺掉。
3. **Android Voice IME 體驗**：
   - 類似 Typeless Android：提供大顆明確的麥克風開始／停止鈕、即時 24 柱波形、目前麥克風名稱、3 秒無聲警示與「切換輸入源」、取消鈕（2 秒分流）、刪字鍵、送出鍵與一鍵切回原鍵盤（`switchToPreviousInputMethod`）。

---

## 4. 開發與驗證流程（嚴格沿用 macOS TDD 標準）

- **Phase 1（Core TDD Subagent）**：建立 Gradle 結構與 ktlint 設定 → 先寫 `:core` 全套單元、SQLite WAL、Crash Recovery 與 200 次壓力 E2E 測試確認 **Red** → 實作 `:core` 至 **100% Green** + `ktlintCheck` 0 錯誤。
- **Phase 2（Android App & E2E Subagent）**：實作 `:app`（Voice IME、Foreground Service、WAV/AAC 音訊管線、Android SQLite Vault、Keystore 加密、Compose 介面、Android 端測試、`build-apk.sh`、`run-live-e2e.sh`）並接入 `.github/workflows/ci.yml` 的 Android CI Job（`:core:test` + `:app:testDebugUnitTest` + `:app:assembleDebug` + `:app:lintDebug` + `ktlintCheck`）。
- **Phase 3（Independent Code Reviewer Subagent）**：全面審查零遺失邊界、Android 14/15 權限與生命週期、IME 安全性、並發安全與測試品質，修到 `APPROVE` 並驗證 GitHub Actions Android + macOS 雙平台 CI 全綠。
