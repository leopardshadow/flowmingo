using System.Text.Json.Nodes;
using Flowmingo.Core.Models;
using Flowmingo.Core.Prompt;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class PromptBuilderTests
{
    [Fact]
    public void FormatPersonalDictionary_ReturnsNonePlaceholderWhenEmptyOrAllDisabled()
    {
        Assert.Equal("(無)", PromptBuilder.FormatPersonalDictionary(Array.Empty<DictionaryEntry>()));

        DictionaryEntry[] disabledOnly =
        [
            new() { Term = "Flowmingo", Hints = ["佛羅明哥"], Enabled = false },
            new() { Term = "   ", Enabled = true },
        ];
        Assert.Equal("(無)", PromptBuilder.FormatPersonalDictionary(disabledOnly));
    }

    [Fact]
    public void FormatPersonalDictionary_FormatsEnabledEntriesWithHintsAndNotesAndSkipsDisabled()
    {
        DictionaryEntry[] entries =
        [
            new()
            {
                Term = "Flowmingo",
                Hints = ["佛羅明哥", " flow mingo ", ""],
                Note = "本專案名稱",
                Enabled = true,
            },
            new()
            {
                Term = "GRDB",
                Hints = ["G R D B", "雞RDB"],
                Note = null,
                Enabled = true,
            },
            new()
            {
                Term = "DisabledTerm",
                Hints = ["ignored"],
                Enabled = false,
            },
            new()
            {
                Term = "WASAPI",
                Hints = Array.Empty<string>(),
                Note = "Windows audio API",
                Enabled = true,
            },
        ];

        string formatted = PromptBuilder.FormatPersonalDictionary(entries);
        string expected = string.Join(
            "\n",
            "- Flowmingo (hints: 佛羅明哥, flow mingo) [note: 本專案名稱]",
            "- GRDB (hints: G R D B, 雞RDB)",
            "- WASAPI [note: Windows audio API]");

        Assert.Equal(expected, formatted);
    }

    [Fact]
    public void BuildSystemPrompt_MatchesSharedSpecAndInjectsPersonalDictionary()
    {
        DictionaryEntry[] entries =
        [
            new()
            {
                Term = "Flowmingo",
                Hints = ["佛羅明哥", "flow mingo"],
                Note = "本專案名稱",
                Enabled = true,
            },
        ];

        string prompt = PromptBuilder.BuildSystemPrompt(entries);

        Assert.Contains("你是 Flowmingo 的專業語音聽寫與文字整理引擎。", prompt, StringComparison.Ordinal);
        Assert.Contains("## 嚴格原則（最高優先）", prompt, StringComparison.Ordinal);
        Assert.Contains("你是「聽寫與潤飾工具」，絕對不是聊天機器人。", prompt, StringComparison.Ordinal);
        Assert.Contains("主要語言為「繁體中文（台灣用語習慣）」", prompt, StringComparison.Ordinal);
        Assert.Contains("中英文與數字之間**必須加上一個半形空白**", prompt, StringComparison.Ordinal);
        Assert.Contains("中文標點符號**一律使用全形**", prompt, StringComparison.Ordinal);
        Assert.Contains("<personal_dictionary>\n- Flowmingo (hints: 佛羅明哥, flow mingo) [note: 本專案名稱]\n</personal_dictionary>", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildResponseSchema_ContainsRequiredStructuredOutputFields()
    {
        JsonObject schema = PromptBuilder.BuildResponseSchema();

        Assert.Equal("OBJECT", schema["type"]?.GetValue<string>());

        JsonObject? properties = schema["properties"]?.AsObject();
        Assert.NotNull(properties);
        Assert.Equal("STRING", properties["raw_transcript"]?["type"]?.GetValue<string>());
        Assert.Equal("STRING", properties["polished_text"]?["type"]?.GetValue<string>());
        Assert.Equal("ARRAY", properties["detected_languages"]?["type"]?.GetValue<string>());
        Assert.Equal("STRING", properties["detected_languages"]?["items"]?["type"]?.GetValue<string>());

        JsonArray? required = schema["required"]?.AsArray();
        Assert.NotNull(required);
        string[] requiredFields = required.Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["raw_transcript", "polished_text", "detected_languages"], requiredFields);
    }
}
