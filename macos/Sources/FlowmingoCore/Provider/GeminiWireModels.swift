import Foundation

struct GeminiGenerateContentRequest: Encodable {
    let systemInstruction: GeminiContent
    let contents: [GeminiContent]
    let generationConfig: GeminiGenerationConfig
}

struct GeminiContent: Encodable {
    let role: String?
    let parts: [GeminiPart]

    init(role: String? = nil, parts: [GeminiPart]) {
        self.role = role
        self.parts = parts
    }
}

struct GeminiPart: Encodable {
    let text: String?
    let inlineData: GeminiInlineData?

    init(text: String) {
        self.text = text
        self.inlineData = nil
    }

    init(inlineData: GeminiInlineData) {
        self.text = nil
        self.inlineData = inlineData
    }
}

struct GeminiInlineData: Encodable {
    let mimeType: String
    let data: String
}

struct GeminiThinkingConfig: Encodable {
    let thinkingBudget: Int?
    let thinkingLevel: String?
}

struct GeminiGenerationConfig: Encodable {
    let responseMimeType: String
    let temperature: Double?
    let responseSchema: JSONValue
    let thinkingConfig: GeminiThinkingConfig?
}

struct GeminiGenerateContentResponse: Decodable {
    let candidates: [GeminiCandidate]?
}

struct GeminiCandidate: Decodable {
    let content: GeminiResponseContent?
}

struct GeminiResponseContent: Decodable {
    let parts: [GeminiResponsePart]?
}

struct GeminiResponsePart: Decodable {
    let text: String?
    let thought: Bool?
}

struct GeminiStructuredDictationOutput: Decodable {
    let rawTranscript: String
    let polishedText: String
    let detectedLanguages: [String]

    enum CodingKeys: String, CodingKey {
        case rawTranscript = "raw_transcript"
        case polishedText = "polished_text"
        case detectedLanguages = "detected_languages"
    }
}
