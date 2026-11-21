# Flowmingo 零遺失錄音與互動狀態機規格（State Machine Contract）

本文件定義 Flowmingo 的 P0 可靠性契約，所有平台（macOS / Android / Windows）與核心測試皆須嚴格遵守。

---

## 1. 狀態定義（RecordingStatus）

| 狀態 | 說明 | 磁碟音檔狀態 | 是否允許自動刪除 |
| :--- | :--- | :--- | :--- |
| `recording` | 正在錄音中，音訊持續串流寫入 `.caf` | 寫入中（`.caf`） | 否 |
| `cancelledSaved` | 使用者錄音 `>= 2.0s` 後按 `Esc` 取消，音檔已安全保留，可在歷史紀錄點擊轉文字 | 已封檔（`.caf`） | 否（僅手動刪除） |
| `recordedPending` | 錄音已安全結束並驗證檔案 `> 0 bytes`，等待轉檔與上傳 | 已封檔（`.caf`） | 否 |
| `transcribing` | 正在呼叫 AI 轉錄與潤飾引擎 | 已封檔（`.caf` + 暫存 `.m4a`） | 否 |
| `retryingScheduled` | 遭遇可重試錯誤（斷網 / Timeout / 429 / 5xx），已排程主動重試 | 完整保留 | 否 |
| `failedActionRequired` | 遭遇需人工介入錯誤（401/403 API Key 無效、額度歸零等），停止自動重試並引導設定 | 完整保留 | 否 |
| `completed` | 雙軌文字已原子寫入資料庫，並視條件安全轉存 `.m4a` | 已壓縮（`.m4a`）或原檔 | 僅在使用者手動刪除時 |

---

## 2. 關鍵互動規則

### 2.1 `Right Option (⌥)` 純單擊偵測
- 僅監聽 `Right Option`（macOS `keyCode == 61`），絕不干擾 `Left Option`。
- 判斷條件：
  1. `Right Option` 按下時記錄 `pressTimestamp`，並啟動靜默 Pre-roll 音訊環形緩衝（防止放開才開始錄造成首字裁切）。
  2. 若按下至放開期間收到任何其他按鍵（`keyDown` 或其他修飾鍵變動），標記為組合鍵，放開時**丟棄緩衝、不觸發切換**。
  3. 放開時若無其他按鍵介入且按住時間 `<= 0.45s`，視為有效單擊：
     - 當前為 `idle` → 切換至 `recording`（將 Pre-roll 緩衝寫入 `.caf` 開頭）。
     - 當前為 `recording` → 安全結束錄音，進入 `recordedPending` → `transcribing`。

### 2.2 `Esc` 取消錄音 2 秒分流規則
- 僅在 `recording` 狀態生效：
  - 錄音時長 `< 2.0 秒`：視為誤觸，停止錄音並清理暫存 `.caf` 與紀錄，回到 `idle`。
  - 錄音時長 `>= 2.0 秒`：安全封檔 `.caf` 並將狀態更新為 `cancelledSaved`，出現在歷史紀錄清單中，使用者隨時可點一下「轉成文字」將其推進至 `recordedPending` → `transcribing`。

### 2.3 明確視覺回饋與 3 秒無聲警示（Silent Mic Watchdog）
- 錄音開始後即時計算每個音訊緩衝的 RMS（dBFS，轉換為 `0.0...1.0` 正規化音量供 HUD 波形渲染）。
- 若從開始錄音起，**連續 `>= 3.0 秒`** 的所有樣本均低於靜音門檻（預設 `-55.0 dBFS`），立即觸發 `silentInputWarning = true`，HUD 轉為警告樣式並顯示目前麥克風名稱與快速切換入口。
- 一旦偵測到有效聲音（RMS `>= -55.0 dBFS`），自動解除無聲警告。

### 2.4 零遺失 6 道鐵律（Zero Audio Loss Invariants）
1. **Write-Ahead 落盤**：開始錄音即先建立資料庫紀錄（`recording`）與磁碟 `.caf` 檔，絕不只暫存於 RAM。
2. **驗證後才推進狀態**：停錄後必須驗證檔案存在且 `fileSizeBytes > 0`，才將狀態更新為 `recordedPending`。
3. **啟動 Crash Recovery**：App 每次啟動掃描：
   - 資料庫中殘留 `recording` 或 `transcribing` 紀錄：若對應音檔存在且 `> 0 bytes`，自動標記為 `retryingScheduled` 並立即納入重試排程；若檔長為 0 則標記 `failedActionRequired (audioCorrupted)`。
   - 磁碟 `recordings/` 目錄中存在未登記於資料庫的孤兒 `.caf` / `.m4a` 檔：自動補建 `retryingScheduled` 紀錄入庫。
4. **安全壓縮替換**：轉錄完成後若要將 `.caf` 壓縮成 `.m4a`，必須先寫入新檔並驗證新 `.m4a` 存在且 `> 0 bytes`，更新資料庫路徑成功後，**最後一步**才移除舊 `.caf`。
5. **DB-First 輸出**：API 回傳結果必須先持久化寫入資料庫並確認狀態為 `completed`，才執行貼上或彈窗。
6. **僅允許顯式手動刪除**：系統永遠不會自動刪除失敗或已取消的錄音；使用者可手動執行「刪除整筆紀錄與音檔」或「僅刪除音檔（保留文字紀錄）」。

### 2.5 主動重試排程（Proactive Retry Policy）
- 可重試錯誤（`networkOffline`, `timeout`, `rateLimited`, `serverError`, `invalidResponse`, `unknown`）：
  - 指數退避延遲序列（秒）：`[2, 5, 15, 30, 60]`（超過第 5 次後每 60 秒或等待網路狀態事件重試，絕不放棄丟棄音檔）。
  - 當網路監測器回報「從離線恢復為連線（`offline -> online`）」時，**立即喚醒所有 `retryingScheduled` 項目進行補送**，不需乾等倒數。
- 需人工介入錯誤（`authInvalid`, `quotaExceeded`）：
  - 轉為 `failedActionRequired`，停止無效輪詢，在 HUD 與歷史紀錄顯示明確指引；使用者更新 API Key 或手動點擊重試即可重新送出。

### 2.6 輸出投遞決策（Paste vs Copy Popup）
轉錄成功寫入歷史紀錄後，依下列規則決定投遞方式：
1. **是否為背景延遲重試完成**（例如斷網幾分鐘後才補送完成，或前景 App / 焦點與停錄當下不同）：
   - **絕不自動 `Cmd+V` 貼上** → 發出通知 / 顯示輕量「補轉錄完成，點此複製」卡片。
2. **即時完成且前景未切換**：
   - 若 `FocusDetector` 判定游標位於可輸入元件 → 執行 Transient Clipboard 貼上並還原原剪貼簿。
   - 若 `FocusDetector` 判定游標**不在**輸入框內 → **不盲貼**，彈出「無輸入框結果卡片」（顯示潤飾文字、可切原稿、一鍵複製按鈕）。
