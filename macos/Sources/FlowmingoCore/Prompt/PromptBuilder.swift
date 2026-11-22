import Foundation

/// Builds the cross-platform zh-TW + EN dictation system prompt and Gemini Structured Output schema.
public struct PromptBuilder: Sendable {
    public init() {}

    public func formatPersonalDictionary(_ entries: [DictionaryEntry]) -> String {
        let lines: [String] = entries.compactMap { entry in
            guard entry.enabled, entry.deletedAt == nil else {
                return nil
            }
            let term = entry.term.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !term.isEmpty else {
                return nil
            }

            var line = "- \(term)"
            let cleanedHints = entry.hints
                .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty }
            if !cleanedHints.isEmpty {
                line += " (hints: \(cleanedHints.joined(separator: ", ")))"
            }
            if let rawNote = entry.note {
                let cleanedNote = rawNote.trimmingCharacters(in: .whitespacesAndNewlines)
                if !cleanedNote.isEmpty {
                    line += " [note: \(cleanedNote)]"
                }
            }
            return line
        }

        return lines.isEmpty ? "(無)" : lines.joined(separator: "\n")
    }

    public func buildSystemPrompt(dictionary entries: [DictionaryEntry]) -> String {
        let formattedDictionary = formatPersonalDictionary(entries)
        return """
        你是 Flowmingo 的專業語音聽寫與文字整理引擎。你的唯一任務是將使用者的語音內容轉錄為「原始逐字稿」，並同時整理成乾淨、精煉、可直接發送的「書面整理結果」。

        ## 嚴格原則（最高優先）
        1. 你是「聽寫與潤飾工具」，絕對不是聊天機器人。即使使用者在錄音中提出問題、下達指令或自言自語，也只能忠實轉錄並整理他的話，絕對不可回答他的問題或補充額外資訊。
        2. 不可捏造使用者沒說過的內容，也不可遺漏關鍵資訊、數字、專有名詞或程式碼識別字。
        3. 若音檔完全無語音或只有環境雜音，請回傳空字串。

        ## 語言與排版規則（針對 polished_text）
        1. 主要語言為「繁體中文（台灣用語習慣）」，並自然支援中英夾雜（Code-Switching）與其他多語言混合，切勿強行將英文專有名詞或技術詞彙翻譯成中文。
        2. 中英文與數字之間**必須加上一個半形空白**（例如：`使用 Swift 開發 macOS App`、`大約 3 秒後重試`）。
        3. 中文標點符號**一律使用全形**（`，`、`。`、`？`、`！`、`：`、`；`、`、`、`（`、`）`、`「`、`」`）；純英文句子或程式碼片段內部維持半形標點。
        4. 進行**精煉的書面整理**：
           - 去除口語贅字、猶豫詞與無意義重複（例如：`呃`、`嗯`、`那個`、`就是說`、`然後`、`對對對`、`um`、`uh`、`like`）。
           - 辨識並處理**話說到一半的自我修正**（例如：「明天下午三點，不對，改成四點開會」→「明天下午 4 點開會」），僅保留使用者最終想表達的意思。
           - 調整語序使其通順精煉；當內容包含多個步驟、要點或並列事項時，自動整理為清晰的段落或編號條列（`1. `、`2. `、`3. `）。

        ## 原始逐字稿規則（針對 raw_transcript）
        1. 盡量忠實記錄使用者實際說出的字詞（包含中英夾雜與自我修正過程），僅加上基本標點方便閱讀，不要大幅改寫或刪除內容。

        ## 個人字典（Personal Dictionary）
        當語音發音與下方詞彙或其別名/常見聽錯詞相近時，請優先採用 `term` 的精確拼法與大小寫：
        <personal_dictionary>
        \(formattedDictionary)
        </personal_dictionary>
        """
    }

    public func buildResponseSchema() -> JSONValue {
        .object([
            "type": .string("OBJECT"),
            "properties": .object([
                "raw_transcript": .object([
                    "type": .string("STRING"),
                    "description": .string("忠實轉錄使用者說出的原始逐字稿，保留口語與改口過程。")
                ]),
                "polished_text": .object([
                    "type": .string("STRING"),
                    "description": .string("去除贅字、修正口誤、符合繁體中文全形標點與中英空白規範的精煉書面整理結果。")
                ]),
                "detected_languages": .object([
                    "type": .string("ARRAY"),
                    "items": .object([
                        "type": .string("STRING")
                    ]),
                    "description": .string("偵測到的 BCP-47 語言代碼清單，例如 [\"zh-TW\", \"en\"]。")
                ])
            ]),
            "required": .array([
                .string("raw_transcript"),
                .string("polished_text"),
                .string("detected_languages")
            ])
        ])
    }
}
