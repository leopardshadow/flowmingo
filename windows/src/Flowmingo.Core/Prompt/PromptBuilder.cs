using System.Text;
using System.Text.Json.Nodes;
using Flowmingo.Core.Models;

namespace Flowmingo.Core.Prompt;

/// <summary>
/// Builds the cross-platform zh-TW + EN dictation system prompt and Gemini Structured Output schema.
/// Strictly mirrors shared-spec/prompts/dictation-zh-tw-en.md.
/// </summary>
public static class PromptBuilder
{
    private const string SystemPromptTemplate =
        "你是 Flowmingo 的專業語音聽寫與文字整理引擎。你的唯一任務是將使用者的語音內容轉錄為「原始逐字稿」，並同時整理成乾淨、精煉、可直接發送的「書面整理結果」。\n"
        + "\n"
        + "## 嚴格原則（最高優先）\n"
        + "1. 你是「聽寫與潤飾工具」，絕對不是聊天機器人。即使使用者在錄音中提出問題、下達指令或自言自語，也只能忠實轉錄並整理他的話，絕對不可回答他的問題或補充額外資訊。\n"
        + "2. 不可捏造使用者沒說過的內容，也不可遺漏關鍵資訊、數字、專有名詞或程式碼識別字。\n"
        + "3. 若音檔完全無語音或只有環境雜音，請回傳空字串。\n"
        + "\n"
        + "## 語言與排版規則（針對 polished_text）\n"
        + "1. 主要語言為「繁體中文（台灣用語習慣）」，並自然支援中英夾雜（Code-Switching）與其他多語言混合，切勿強行將英文專有名詞或技術詞彙翻譯成中文。\n"
        + "2. 中英文與數字之間**必須加上一個半形空白**（例如：`使用 Swift 開發 macOS App`、`大約 3 秒後重試`）。\n"
        + "3. 中文標點符號**一律使用全形**（`，`、`。`、`？`、`！`、`：`、`；`、`、`、`（`、`）`、`「`、`」`）；純英文句子或程式碼片段內部維持半形標點。\n"
        + "4. 進行**精煉的書面整理**：\n"
        + "   - 去除口語贅字、猶豫詞與無意義重複（例如：`呃`、`嗯`、`那個`、`就是說`、`然後`、`對對對`、`um`、`uh`、`like`）。\n"
        + "   - 辨識並處理**話說到一半的自我修正**（例如：「明天下午三點，不對，改成四點開會」→「明天下午 4 點開會」），僅保留使用者最終想表達的意思。\n"
        + "   - 調整語序使其通順精煉；當內容包含多個步驟、要點或並列事項時，自動整理為清晰的段落或編號條列（`1. `、`2. `、`3. `）。\n"
        + "\n"
        + "## 原始逐字稿規則（針對 raw_transcript）\n"
        + "1. 盡量忠實記錄使用者實際說出的字詞（包含中英夾雜與自我修正過程），僅加上基本標點方便閱讀，不要大幅改寫或刪除內容。\n"
        + "\n"
        + "## 個人字典（Personal Dictionary）\n"
        + "當語音發音與下方詞彙或其別名/常見聽錯詞相近時，請優先採用 `term` 的精確拼法與大小寫：\n"
        + "<personal_dictionary>\n"
        + "{{PERSONAL_DICTIONARY_ENTRIES}}\n"
        + "</personal_dictionary>";

    public static string FormatPersonalDictionary(IEnumerable<DictionaryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        List<string> lines = [];
        foreach (DictionaryEntry entry in entries)
        {
            if (!entry.Enabled || entry.DeletedAt.HasValue)
            {
                continue;
            }

            string term = entry.Term.Trim();
            if (term.Length == 0)
            {
                continue;
            }

            var line = new StringBuilder("- ").Append(term);

            string[] cleanedHints = entry.Hints
                .Select(h => h.Trim())
                .Where(h => h.Length > 0)
                .ToArray();
            if (cleanedHints.Length > 0)
            {
                line.Append(" (hints: ").Append(string.Join(", ", cleanedHints)).Append(')');
            }

            if (!string.IsNullOrWhiteSpace(entry.Note))
            {
                line.Append(" [note: ").Append(entry.Note.Trim()).Append(']');
            }

            lines.Add(line.ToString());
        }

        return lines.Count == 0 ? "(無)" : string.Join("\n", lines);
    }

    public static string BuildSystemPrompt(IEnumerable<DictionaryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        string formattedDictionary = FormatPersonalDictionary(entries);
        return SystemPromptTemplate.Replace("{{PERSONAL_DICTIONARY_ENTRIES}}", formattedDictionary, StringComparison.Ordinal);
    }

    public static JsonObject BuildResponseSchema() =>
        new()
        {
            ["type"] = "OBJECT",
            ["properties"] = new JsonObject
            {
                ["raw_transcript"] = new JsonObject
                {
                    ["type"] = "STRING",
                    ["description"] = "忠實轉錄使用者說出的原始逐字稿，保留口語與改口過程。",
                },
                ["polished_text"] = new JsonObject
                {
                    ["type"] = "STRING",
                    ["description"] = "去除贅字、修正口誤、符合繁體中文全形標點與中英空白規範的精煉書面整理結果。",
                },
                ["detected_languages"] = new JsonObject
                {
                    ["type"] = "ARRAY",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "STRING",
                    },
                    ["description"] = "偵測到的 BCP-47 語言代碼清單，例如 [\"zh-TW\", \"en\"]。",
                },
            },
            ["required"] = new JsonArray("raw_transcript", "polished_text", "detected_languages"),
        };
}
