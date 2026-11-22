package com.flowmingo.core.prompt

import com.flowmingo.core.model.DictionaryEntry
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class PromptBuilderTest {
    private val builder = PromptBuilder()

    @Test
    fun `formatPersonalDictionary renders placeholder when empty or all disabled`() {
        assertEquals("(無)", builder.formatPersonalDictionary(emptyList()))
        assertEquals(
            "(無)",
            builder.formatPersonalDictionary(
                listOf(
                    DictionaryEntry(term = "Flowmingo", hints = listOf("佛羅明哥"), enabled = false),
                    DictionaryEntry(term = "   ", enabled = true),
                ),
            ),
        )
    }

    @Test
    fun `formatPersonalDictionary formats enabled entries with hints and notes cleanly`() {
        val formatted =
            builder.formatPersonalDictionary(
                listOf(
                    DictionaryEntry(
                        term = "Flowmingo",
                        hints = listOf("佛羅明哥", " flow mingo ", ""),
                        note = "本專案名稱",
                        enabled = true,
                    ),
                    DictionaryEntry(
                        term = "GRDB",
                        hints = listOf("G R D B", "雞RDB"),
                        note = "   ",
                        enabled = true,
                    ),
                    DictionaryEntry(
                        term = "DisabledTerm",
                        hints = listOf("ignored"),
                        enabled = false,
                    ),
                    DictionaryEntry(
                        term = "Kotlin",
                        hints = emptyList(),
                        note = "程式語言",
                        enabled = true,
                    ),
                ),
            )

        assertEquals(
            """
            - Flowmingo (hints: 佛羅明哥, flow mingo) [note: 本專案名稱]
            - GRDB (hints: G R D B, 雞RDB)
            - Kotlin [note: 程式語言]
            """.trimIndent(),
            formatted,
        )
        assertFalse(formatted.contains("DisabledTerm"))
    }

    @Test
    fun `buildSystemPrompt enforces zh-TW EN spacing, punctuation, never-chat-back, and dictionary block`() {
        val prompt =
            builder.buildSystemPrompt(
                listOf(DictionaryEntry(term = "Flowmingo", hints = listOf("佛羅明哥"), note = "本專案名稱")),
            )

        assertTrue(prompt.contains("絕對不是聊天機器人"))
        assertTrue(prompt.contains("繁體中文（台灣用語習慣）"))
        assertTrue(prompt.contains("中英文與數字之間**必須加上一個半形空白**"))
        assertTrue(prompt.contains("中文標點符號**一律使用全形**"))
        assertTrue(prompt.contains("話說到一半的自我修正"))
        assertTrue(prompt.contains("<personal_dictionary>"))
        assertTrue(prompt.contains("- Flowmingo (hints: 佛羅明哥) [note: 本專案名稱]"))
        assertTrue(prompt.contains("</personal_dictionary>"))
    }

    @Test
    fun `buildResponseSchema returns strict Gemini JSON schema with required fields`() {
        val schema = builder.buildResponseSchema()
        assertEquals("OBJECT", schema["type"]?.jsonPrimitive?.content)

        val properties = schema["properties"]?.jsonObject
        assertEquals(
            "STRING",
            properties
                ?.get("raw_transcript")
                ?.jsonObject
                ?.get("type")
                ?.jsonPrimitive
                ?.content,
        )
        assertEquals(
            "STRING",
            properties
                ?.get("polished_text")
                ?.jsonObject
                ?.get("type")
                ?.jsonPrimitive
                ?.content,
        )
        assertEquals(
            "ARRAY",
            properties
                ?.get("detected_languages")
                ?.jsonObject
                ?.get("type")
                ?.jsonPrimitive
                ?.content,
        )
        assertEquals(
            "STRING",
            properties
                ?.get("detected_languages")
                ?.jsonObject
                ?.get("items")
                ?.jsonObject
                ?.get("type")
                ?.jsonPrimitive
                ?.content,
        )

        val required = schema["required"]?.jsonArray?.map { it.jsonPrimitive.content }
        assertEquals(listOf("raw_transcript", "polished_text", "detected_languages"), required)
    }
}
