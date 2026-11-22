# Flowmingo 跨平台個人字典同步規格（Private GitHub Gist Sync Contract）

本文件定義 Flowmingo 跨平台（**macOS / Windows / Android**）共用個人字典的單一事實來源（Single Source of Truth），確保三台裝置能以零自架後端、低頻率批次推送、零刪除復活與零資料遺失的方式自動同步 `flowmingo-dictionary.json`。

---

## 1. 傳輸與儲存契約（GitHub Gist API）

| 項目 | 規格 |
| :--- | :--- |
| **Gist 檔案名稱** | `flowmingo-dictionary.json`（UTF-8 Pretty-Printed JSON 陣列，對齊 `schemas/dictionary.schema.json`） |
| **Gist 可見性** | 固定為 **Secret Gist（`"public": false`）**，絕不建立公開 Gist |
| **Gist 說明** | `Flowmingo Personal Dictionary (Cross-Platform Sync)` |
| **認證方式** | GitHub Classic PAT（僅需勾選單一 `gist` scope）→ `Authorization: Bearer <token>`、`Accept: application/vnd.github+json`、`X-GitHub-Api-Version: 2022-11-28`、`User-Agent: Flowmingo` |
| **Token 安全儲存** | macOS：Keychain（獨立 account `github-gist-token`）；Windows：DPAPI `CurrentUser` 加密檔；Android：Android Keystore AES-256-GCM 加密儲存 |
| **Gist 自動發現與建立** | 若尚未綁定 `gistId`：<br>1. 呼叫 `GET /gists?per_page=100` 搜尋帳號中含 `flowmingo-dictionary.json` 的 Gist（優先選 `public == false` 且最近更新者）。<br>2. 若找到 → 自動綁定該 `gistId` 並執行雙向合併（第 2、3 台裝置不需手動貼 Gist ID）。<br>3. 若找不到 → 呼叫 `POST /gists` 建立新的 Secret Gist，寫入合併後詞條並記下 `gistId`。 |

---

## 2. 軟刪除 Tombstone 與 SQLite 升級契約

1. **Schema 向下相容**：
   - `dictionary_entries` 資料表新增可空欄位 `deleted_at INTEGER`（Unix 毫秒，與 `created_at` / `updated_at` 一致）。
   - 啟動開庫時執行冪等升級（若欄位不存在則 `ALTER TABLE dictionary_entries ADD COLUMN deleted_at INTEGER;`）。
2. **刪除行為（Tombstone）**：
   - 使用者在 UI 刪除詞條時，**改為軟刪除**：將該筆 `deletedAt = now`、`updatedAt = now`、`enabled = false`、`syncStatus = pendingUpload`。
   - **一般讀取與 Prompt 注入嚴格過濾**：`GetDictionaryEntries(...)`、UI 詞條清單、手動「匯出 JSON」及 `PromptBuilder` **一律排除 `deletedAt != null`**，絕不會把已刪除詞條注入 Gemini Prompt。
   - **同步專用讀取**：新增 `GetAllDictionaryEntriesIncludingDeleted()` 供同步引擎與遠端合併，確保「A 裝置刪除 → B/C 裝置同步後同樣刪除，絕不復活」。
3. **本機新增／編輯／切換啟用**：
   - 寫入 SQLite 時一律更新 `updatedAt = now`、`deletedAt = null`、`syncStatus = pendingUpload`。

---

## 3. 確定性雙向合併演算法（Deterministic LWW Merge）

`DictionarySyncMerger.Merge(localEntries, remoteEntries)` 必須在 macOS / Windows / Android 三平台產出完全一致的結果：

1. **相同 `id`（UUID 不分大小寫）比對**：
   - 比較 `updatedAt`（精確至毫秒）：較新者勝出（含 Tombstone `deletedAt != null` 勝出，確保刪除傳播）。
   - 若 `updatedAt` 完全相同（毫秒相等）：採確定性平手規則 — `deletedAt != null` 優先於未刪除；否則依 `term` 字典序 / `enabled` / `hints` 數量穩定排序。
2. **跨裝置重複建立同一詞條（不同 `id` 但相同正規化 `term`）**：
   - 若遠端一筆**未刪除**詞條的 `id` 不存在於本機，但其 `term.Trim().ToLowerInvariant()` 與本機另一筆**未刪除**詞條相同：
     - 視為同一邏輯詞條合併：保留 `updatedAt` 較新者的 `id`、`term`、`note`、`enabled`，並將雙方的 `hints` 做去重聯集（保留原大小寫、不分大小寫去重）。
     - 被合併取代的舊 `id` 轉為 Tombstone（`deletedAt = max(updatedAt)`）或從本機收斂，避免出現重複列。
3. **是否需要回推遠端（`shouldPushToRemote`）**：
   - 比較「合併後清單」與「原始 `remoteEntries`」的語意內容（忽略 `syncStatus`）。
   - 只有在**合併後與遠端確實有差異**（例如本機有新增、修改、刪除或跨裝置合併了 `hints`）時，`shouldPushToRemote` 才為 `true` 並執行一次 `PATCH /gists/{id}`。
   - 若遠端已完全包含最新狀態，**絕不發送多餘的 `PATCH`**。
4. **同步成功收尾**：
   - 將合併後的變更寫回本機 SQLite，所有已與遠端對齊的詞條將 `syncStatus` 標記為 `synced`。

---

## 4. 排程與防頻繁請求策略（5 分鐘批次自動同步 + 立即同步鈕）

為避免使用者連續新增 10 個詞條觸發 10 次 API 請求，所有平台必須嚴格遵守以下排程契約：

| 觸發時機 | 行為 |
| :--- | :--- |
| **App 啟動時** | 若已設定 GitHub Token 且處於連線狀態，背景執行 1 次自動同步（不阻塞啟動，離線靜默跳過）。 |
| **本機新增／編輯／刪除詞條** | 僅即時落盤 SQLite 並標記 `syncStatus = pendingUpload`；**不立刻打 Gist API**，由 5 分鐘週期或手動按鈕一次批次推送。 |
| **每 5 分鐘（`300 秒`）自動週期** | 1. 未設定 Token 或離線 → 靜默跳過。<br>2. 若本機有 `pendingUpload` 變更 → 執行完整 Pull + 合併 + **單次批次 `PATCH`**。<br>3. 若本機無變更 → 發送條件請求 `GET /gists/{id}` 搭配 `If-None-Match: <lastETag>`：<br>&nbsp;&nbsp;- 遠端回 `304 Not Modified` → 直接結束（0 寫入、0 PATCH、極省配額）。<br>&nbsp;&nbsp;- 遠端回 `200 OK` → 合併遠端新詞條入庫、更新 UI 與 `ETag`。 |
| **設定頁「立即同步」按鈕** | 立即觸發單飛鎖（single-flight）保護的完整同步，不受 5 分鐘冷卻限制；同步完回報狀態（如「已同步 24 筆 · 剛才」或明確錯誤原因）。 |

---

## 5. 錯誤分類與零遺失保護

- **`401` / `403`（非 Rate Limit）**：分類為 `authInvalid`，顯示明確提示「GitHub Token 無效或未勾選 `gist` 權限」，保留本機 `pendingUpload` 絕不遺失。
- **`404`**：分類為 `gistNotFound`，提示檢查 Gist ID 或清空 Gist ID 讓 App 重新自動尋找/建立。
- **`429` 或 `403` Rate Limit / `5xx` / 斷網 / Timeout**：分類為可重試錯誤，保留所有 `pendingUpload` 詞條於 SQLite，等待下一個 5 分鐘週期或手動重試自動補推。
- **並發保護**：同一時間最多允許 1 筆同步任務執行（single-flight）；連續狂點「立即同步」或週期觸發重疊時安全合併或略過。
