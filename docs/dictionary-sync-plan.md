# Flowmingo 跨平台個人字典 Gist 自動同步 — 實作計畫（macOS + Windows + Android）

本計畫依循 [shared-spec/dictionary-sync.md](../shared-spec/dictionary-sync.md) 與 [shared-spec/schemas/dictionary.schema.json](../shared-spec/schemas/dictionary.schema.json)，同步升級 **macOS**、**Windows** 與 **Android** 三大平台，達成：
- **每 5 分鐘自動批次同步**（連續新增/修改 10 個詞條只合併成 1 次 `PATCH`；無本機變動時用 `If-None-Match` ETag 輕量檢查 `304 Not Modified`）。
- **App 啟動背景自動同步** + **設定頁「立即同步」按鈕**。
- **自動偵測或建立 Secret Gist（`flowmingo-dictionary.json`）**，跨裝置只需貼同一把 GitHub Classic PAT（`gist` scope）。
- **軟刪除 Tombstone（`deletedAt`）+ 確定性 LWW 雙向合併**，刪除跨裝置不復活、離線修改零遺失。

---

## 1. 三平台模組與檔案規劃

| 平台 | 核心同步引擎 & 資料庫升級 | 系統層（安全 Token + 5 分鐘排程） | UI（個人字典分頁同步卡片） |
| :--- | :--- | :--- | :--- |
| **macOS** (`macos/`) | `FlowmingoCore`: `DictionaryEntry.deletedAt`、`SQLiteRecordingVault` 軟刪除與遷移、`DictionarySyncMerger`、`GitHubGistDictionarySyncEngine` | `FlowmingoMacKit`: `KeychainStore` (`github-gist-token`)、`AppState` 5 分鐘背景排程 + 啟動自動同步 | `SettingsTabs.swift`: GitHub Token、Gist ID（選填/自動綁定）、自動同步開關（5 分鐘）、「立即同步」按鈕、最後同步時間與狀態 |
| **Windows** (`windows/`) | `Flowmingo.Core`: `DictionaryEntry.DeletedAt`、`SqliteRecordingVault` 軟刪除與遷移、`DictionarySyncMerger`、`GitHubGistDictionarySyncEngine` | `Flowmingo.WinKit` + `Flowmingo.Win`: `DpapiApiKeyStore` (`github-gist-token.dpapi`)、`AppSettings`、`FlowmingoAppController` + `App.xaml.cs` 5 分鐘 `DispatcherTimer` | `SettingsWindow.xaml(.cs)`: 個人字典分頁頂部加入 Gist 同步設定與「立即同步」按鈕、狀態與最後同步時間 |
| **Android** (`android/`) | `:core`: `DictionaryEntry.deletedAt`、`JdbcSQLiteRecordingVault` 軟刪除與遷移、`DictionarySyncMerger`、`GitHubGistDictionarySyncEngine` | `:app`: `AndroidSQLiteRecordingVault` 軟刪除與遷移、`KeystoreGistTokenStore`、`AppViewModel` 啟動自動同步 + 5 分鐘協程排程 | `DictionaryScreen.kt`: 個人字典頁加入 Gist 同步卡片（Token、Gist ID、5 分鐘自動同步開關、「立即同步」按鈕與狀態） |

---

## 2. 嚴格工程流程（TDD → Reviewer → 全平台 CI）

1. **Commit 1**：更新 `shared-spec/schemas/dictionary.schema.json`，新增 `shared-spec/dictionary-sync.md` 與本實作計畫 `docs/dictionary-sync-plan.md`。
2. **三個獨立 TDD Subagents 並行實作（Red → Green）**：
   - **Windows Gist Sync TDD Engineer**：先寫 `DictionarySyncMergerTests` + `GitHubGistDictionarySyncEngineTests` + `SqliteRecordingVault` 軟刪除與 `FlowmingoAppController` 5 分鐘批次排程測試確認 **Red** → 實作至 **100% Green** + `dotnet format --verify-no-changes` + `TreatWarningsAsErrors` 0 警告。
   - **Android Gist Sync TDD Engineer**：先寫 `:core` 與 `:app` 軟刪除／合併／Gist Sync / 5 分鐘排程測試確認 **Red** → 實作至 **100% Green** + `ktlintCheck` + `:core:test` + `:app:testDebugUnitTest` + `:app:lintDebug` 全過。
   - **macOS Gist Sync TDD Engineer**：先寫 `FlowmingoCoreTests`（合併、Tombstone、ETag 304、自動尋找/建立 Secret Gist、批次 5 分鐘防抖、Prompt 排除軟刪除）→ 實作 `FlowmingoCore` + `FlowmingoMacKit` + `SettingsTabs.swift` 並遵循 `.swiftlint.yml` 嚴格規則（推送後由 GitHub Actions `macos-15` 與 `swift:6.0-jammy` 完整驗證）。
3. **獨立 Code Reviewer Subagent**：跨三平台審查合併演算法等價性、Tombstone 過濾、Token 安全、單飛鎖並發安全與 UI 體驗直到 **`APPROVE`**。
4. **GitHub Actions 四平台 CI 全綠驗證**：確認 `macOS 15`、`Ubuntu Core`、`Android`、`Windows` 四條 CI 全綠並更新預覽版產物。
