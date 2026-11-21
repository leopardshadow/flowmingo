import FlowmingoCore
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest

private actor MockHTTPClient: HTTPClient {
    var capturedRequests: [URLRequest] = []
    var nextResult: Result<HTTPResponseData, Error>

    init(nextResult: Result<HTTPResponseData, Error>) {
        self.nextResult = nextResult
    }

    func send(_ request: URLRequest) async throws -> HTTPResponseData {
        capturedRequests.append(request)
        return try nextResult.get()
    }
}

final class GeminiAudioProviderTests: XCTestCase {
    func testBuildURLRequestIncludesModelURLApiKeyHeaderInlineAudioAndStructuredSchema() throws {
        let client = MockHTTPClient(nextResult: .success(HTTPResponseData(statusCode: 200, data: Data())))
        let provider = GeminiAudioProvider(model: "gemini-2.5-flash", httpClient: client)
        let audioBytes = Data("mock-m4a-payload".utf8)
        let entries = [DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥"], enabled: true)]

        let request = TranscriptionRequest(
            audioData: audioBytes,
            audioFormat: .m4a,
            dictionaryEntries: entries,
            apiKey: "test-gemini-key-123"
        )

        let urlRequest = try provider.buildURLRequest(for: request)
        XCTAssertEqual(urlRequest.httpMethod, "POST")
        XCTAssertEqual(
            urlRequest.url?.absoluteString,
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent"
        )
        XCTAssertEqual(urlRequest.value(forHTTPHeaderField: "x-goog-api-key"), "test-gemini-key-123")
        XCTAssertEqual(urlRequest.value(forHTTPHeaderField: "Content-Type"), "application/json")

        let bodyData = try XCTUnwrap(urlRequest.httpBody)
        let jsonObject = try XCTUnwrap(JSONSerialization.jsonObject(with: bodyData) as? [String: Any])

        let systemInstruction = try XCTUnwrap(jsonObject["systemInstruction"] as? [String: Any])
        let systemParts = try XCTUnwrap(systemInstruction["parts"] as? [[String: Any]])
        let systemText = try XCTUnwrap(systemParts.first?["text"] as? String)
        XCTAssertTrue(systemText.contains("Flowmingo"))

        let contents = try XCTUnwrap(jsonObject["contents"] as? [[String: Any]])
        let userParts = try XCTUnwrap(contents.first?["parts"] as? [[String: Any]])
        let inlinePart = try XCTUnwrap(userParts.first(where: { $0["inlineData"] != nil }))
        let inlineData = try XCTUnwrap(inlinePart["inlineData"] as? [String: Any])
        XCTAssertEqual(inlineData["mimeType"] as? String, "audio/mp4")
        XCTAssertEqual(inlineData["data"] as? String, audioBytes.base64EncodedString())

        let genConfig = try XCTUnwrap(jsonObject["generationConfig"] as? [String: Any])
        XCTAssertEqual(genConfig["responseMimeType"] as? String, "application/json")
        let responseSchema = try XCTUnwrap(genConfig["responseSchema"] as? [String: Any])
        XCTAssertEqual(responseSchema["type"] as? String, "OBJECT")
    }

    func testTranscribeParsesSuccessfulDualOutputJSON() async throws {
        let innerJSON = """
        {
          "raw_transcript": "呃我用 Swift 寫 Flowmingo，不對，是 SwiftUI。",
          "polished_text": "我使用 SwiftUI 開發 Flowmingo。",
          "detected_languages": ["zh-TW", "en"]
        }
        """
        let envelope: [String: Any] = [
            "candidates": [
                [
                    "content": [
                        "parts": [
                            ["text": innerJSON]
                        ]
                    ]
                ]
            ]
        ]
        let responseData = try JSONSerialization.data(withJSONObject: envelope)
        let client = MockHTTPClient(nextResult: .success(HTTPResponseData(statusCode: 200, data: responseData)))
        let provider = GeminiAudioProvider(httpClient: client)

        let result = try await provider.transcribe(
            TranscriptionRequest(audioData: Data("abc".utf8), audioFormat: .caf, apiKey: "valid-key")
        )

        XCTAssertEqual(result.rawTranscript, "呃我用 Swift 寫 Flowmingo，不對，是 SwiftUI。")
        XCTAssertEqual(result.polishedText, "我使用 SwiftUI 開發 Flowmingo。")
        XCTAssertEqual(result.detectedLanguages, ["zh-TW", "en"])
        XCTAssertEqual(result.providerId, "gemini-flash")
        XCTAssertGreaterThanOrEqual(result.latencyMs, 0)
    }

    func testHTTPErrorMappingCoversAuthRateLimitServerAndMalformedJSON() async throws {
        XCTAssertEqual(GeminiAudioProvider.mapHTTPStatus(401).kind, .authInvalid)
        XCTAssertEqual(GeminiAudioProvider.mapHTTPStatus(403).kind, .authInvalid)
        XCTAssertEqual(GeminiAudioProvider.mapHTTPStatus(429).kind, .rateLimited)
        XCTAssertEqual(GeminiAudioProvider.mapHTTPStatus(500).kind, .serverError)
        XCTAssertEqual(GeminiAudioProvider.mapHTTPStatus(503).kind, .serverError)

        XCTAssertEqual(GeminiAudioProvider.mapTransportError(URLError(.timedOut)).kind, .timeout)
        XCTAssertEqual(GeminiAudioProvider.mapTransportError(URLError(.notConnectedToInternet)).kind, .networkOffline)

        let malformedClient = MockHTTPClient(
            nextResult: .success(HTTPResponseData(statusCode: 200, data: Data("not-valid-json".utf8)))
        )
        let provider = GeminiAudioProvider(httpClient: malformedClient)

        do {
            _ = try await provider.transcribe(
                TranscriptionRequest(audioData: Data("abc".utf8), audioFormat: .caf, apiKey: "key")
            )
            XCTFail("Expected invalidResponse for malformed JSON")
        } catch let error as TranscriptionError {
            XCTAssertEqual(error.kind, .invalidResponse)
        }
    }

    func testTranscribePropagatesHTTP401AsAuthInvalid() async throws {
        let client = MockHTTPClient(
            nextResult: .success(HTTPResponseData(statusCode: 401, data: Data("{\"error\":\"invalid\"}".utf8)))
        )
        let provider = GeminiAudioProvider(httpClient: client)

        do {
            _ = try await provider.transcribe(
                TranscriptionRequest(audioData: Data("abc".utf8), audioFormat: .caf, apiKey: "bad-key")
            )
            XCTFail("Expected authInvalid error")
        } catch let error as TranscriptionError {
            XCTAssertEqual(error.kind, .authInvalid)
            XCTAssertEqual(error.httpStatusCode, 401)
        }
    }

    func testGemini25FlashDisablesThinkingBudgetAndSkipsThoughtParts() async throws {
        let innerJSON = """
        {
          "raw_transcript": "測試思考模式",
          "polished_text": "測試思考模式。",
          "detected_languages": ["zh-TW"]
        }
        """
        let envelope: [String: Any] = [
            "candidates": [
                [
                    "content": [
                        "parts": [
                            ["thought": true, "text": "Let me think step by step about the audio..."],
                            ["text": innerJSON]
                        ]
                    ]
                ]
            ]
        ]
        let responseData = try JSONSerialization.data(withJSONObject: envelope)
        let client = MockHTTPClient(nextResult: .success(HTTPResponseData(statusCode: 200, data: responseData)))
        let provider = GeminiAudioProvider(model: "gemini-2.5-flash", httpClient: client)

        let request = TranscriptionRequest(audioData: Data("m4a".utf8), audioFormat: .m4a, apiKey: "valid-key")
        let urlRequest = try provider.buildURLRequest(for: request)
        let bodyData = try XCTUnwrap(urlRequest.httpBody)
        let bodyJSON = try XCTUnwrap(JSONSerialization.jsonObject(with: bodyData) as? [String: Any])
        let genConfig = try XCTUnwrap(bodyJSON["generationConfig"] as? [String: Any])
        let thinkingConfig = try XCTUnwrap(genConfig["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(thinkingConfig["thinkingBudget"] as? Int, 0)

        let result = try await provider.transcribe(request)
        XCTAssertEqual(result.polishedText, "測試思考模式。")
        XCTAssertEqual(result.rawTranscript, "測試思考模式")
    }

    func testGemini35And38ModelsUseThinkingLevelWithoutLegacyTemperature() throws {
        let client = MockHTTPClient(nextResult: .success(HTTPResponseData(statusCode: 200, data: Data())))
        let sampleReq = TranscriptionRequest(audioData: Data("m4a".utf8), audioFormat: .m4a, apiKey: "key")

        let liteProvider = GeminiAudioProvider(model: "gemini-3.5-flash-lite", httpClient: client)
        let liteBody = try XCTUnwrap(try liteProvider.buildURLRequest(for: sampleReq).httpBody)
        let liteJSON = try XCTUnwrap(JSONSerialization.jsonObject(with: liteBody) as? [String: Any])
        let liteGen = try XCTUnwrap(liteJSON["generationConfig"] as? [String: Any])
        let liteThinking = try XCTUnwrap(liteGen["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(liteThinking["thinkingLevel"] as? String, "minimal")
        XCTAssertNil(liteThinking["thinkingBudget"])
        XCTAssertNil(liteGen["temperature"])

        let flash38Provider = GeminiAudioProvider(model: "gemini-3.8-flash", httpClient: client)
        let flash38Body = try XCTUnwrap(try flash38Provider.buildURLRequest(for: sampleReq).httpBody)
        let flash38JSON = try XCTUnwrap(JSONSerialization.jsonObject(with: flash38Body) as? [String: Any])
        let flash38Gen = try XCTUnwrap(flash38JSON["generationConfig"] as? [String: Any])
        let flash38Thinking = try XCTUnwrap(flash38Gen["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(flash38Thinking["thinkingLevel"] as? String, "low")
        XCTAssertNil(flash38Gen["temperature"])
    }

    func testMapHTTPStatusHandles400ApiKeyInvalidAndQuotaExhausted() {
        let keyInvalidBody = """
        {
          "error": {
            "code": 400,
            "message": "API key not valid. Please pass a valid API key.",
            "status": "INVALID_ARGUMENT",
            "details": [{"reason": "API_KEY_INVALID"}]
          }
        }
        """
        XCTAssertEqual(
            GeminiAudioProvider.mapHTTPStatus(400, responseBody: keyInvalidBody).kind,
            .authInvalid
        )

        let quotaBody = """
        {
          "error": {
            "code": 429,
            "message": "You exceeded your current quota, please check your plan and billing details.",
            "status": "RESOURCE_EXHAUSTED"
          }
        }
        """
        XCTAssertEqual(
            GeminiAudioProvider.mapHTTPStatus(429, responseBody: quotaBody).kind,
            .quotaExceeded
        )

        let transientRateLimitBody = """
        {
          "error": {
            "code": 429,
            "message": "Too many requests per minute, slow down.",
            "status": "RESOURCE_EXHAUSTED"
          }
        }
        """
        XCTAssertEqual(
            GeminiAudioProvider.mapHTTPStatus(429, responseBody: transientRateLimitBody).kind,
            .rateLimited
        )

        let billingForbiddenBody = """
        {
          "error": {
            "code": 403,
            "message": "Billing account not enabled for this project quota.",
            "status": "PERMISSION_DENIED"
          }
        }
        """
        XCTAssertEqual(
            GeminiAudioProvider.mapHTTPStatus(403, responseBody: billingForbiddenBody).kind,
            .quotaExceeded
        )
    }
}
