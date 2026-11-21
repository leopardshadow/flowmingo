import FlowmingoCore
import XCTest

final class PromptBuilderTests: XCTestCase {
    func testSystemPromptContainsAllCoreDictationRules() {
        let builder = PromptBuilder()
        let prompt = builder.buildSystemPrompt(dictionary: [])

        XCTAssertTrue(prompt.contains("半形空白"), "Must specify half-width space between zh-TW and EN/numbers")
        XCTAssertTrue(prompt.contains("全形"), "Must specify full-width Chinese punctuation")
        XCTAssertTrue(prompt.contains("精煉的書面整理"), "Must specify concise written cleanup")
        XCTAssertTrue(prompt.contains("絕對不是聊天機器人"), "Must forbid chatbot behavior")
        XCTAssertTrue(prompt.contains("自我修正"), "Must handle mid-sentence self-corrections")
        XCTAssertTrue(prompt.contains("raw_transcript"), "Must specify raw_transcript rules")
        XCTAssertTrue(prompt.contains("polished_text"), "Must specify polished_text rules")
        XCTAssertTrue(prompt.contains("<personal_dictionary>\n(無)\n</personal_dictionary>"))
    }

    func testPersonalDictionaryFormattingIncludesHintsNotesAndFiltersDisabled() {
        let builder = PromptBuilder()
        let entries = [
            DictionaryEntry(
                term: "Flowmingo",
                hints: ["佛羅明哥", "flow mingo"],
                note: "本專案名稱",
                enabled: true
            ),
            DictionaryEntry(
                term: "GRDB",
                hints: ["G R D B", "雞RDB"],
                note: nil,
                enabled: true
            ),
            DictionaryEntry(
                term: "DisabledTerm",
                hints: ["ignored"],
                note: "should not appear",
                enabled: false
            ),
            DictionaryEntry(
                term: "SwiftUI",
                hints: [],
                note: "UI framework",
                enabled: true
            )
        ]

        let formatted = builder.formatPersonalDictionary(entries)
        let lines = formatted.components(separatedBy: "\n")

        XCTAssertEqual(
            lines,
            [
                "- Flowmingo (hints: 佛羅明哥, flow mingo) [note: 本專案名稱]",
                "- GRDB (hints: G R D B, 雞RDB)",
                "- SwiftUI [note: UI framework]"
            ]
        )
        XCTAssertFalse(formatted.contains("DisabledTerm"))

        let prompt = builder.buildSystemPrompt(dictionary: entries)
        XCTAssertTrue(prompt.contains("<personal_dictionary>\n\(formatted)\n</personal_dictionary>"))
    }

    func testBuildResponseSchemaMatchesGeminiStructuredOutputContract() throws {
        let builder = PromptBuilder()
        let schema = builder.buildResponseSchema()

        guard case .object(let root) = schema else {
            return XCTFail("Schema root must be an object")
        }

        XCTAssertEqual(root["type"], .string("OBJECT"))
        XCTAssertEqual(
            root["required"],
            .array([.string("raw_transcript"), .string("polished_text"), .string("detected_languages")])
        )

        guard case .object(let properties) = root["properties"] else {
            return XCTFail("Schema must define properties object")
        }

        guard case .object(let rawProp) = properties["raw_transcript"],
              case .object(let polishedProp) = properties["polished_text"],
              case .object(let langsProp) = properties["detected_languages"] else {
            return XCTFail("Schema missing required property definitions")
        }

        XCTAssertEqual(rawProp["type"], .string("STRING"))
        XCTAssertEqual(polishedProp["type"], .string("STRING"))
        XCTAssertEqual(langsProp["type"], .string("ARRAY"))
        if case .object(let items) = langsProp["items"] {
            XCTAssertEqual(items["type"], .string("STRING"))
        } else {
            XCTFail("detected_languages must specify string items")
        }
    }
}
