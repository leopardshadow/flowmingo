import FlowmingoCore
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest

private actor ScriptedHTTPClient: HTTPClient {
    var capturedRequests: [URLRequest] = []
    private var responses: [Result<HTTPResponseData, Error>]

    init(responses: [Result<HTTPResponseData, Error>]) {
        self.responses = responses
    }

    func send(_ request: URLRequest) async throws -> HTTPResponseData {
        capturedRequests.append(request)
        guard !responses.isEmpty else {
            return HTTPResponseData(statusCode: 500, data: Data("No scripted response left".utf8))
        }
        return try responses.removeFirst().get()
    }
}

final class GeminiResilienceTests: XCTestCase {
    private static let fastPolicy = GeminiResiliencePolicy(
        sameModelRetryDelaysSeconds: [0],
        fallbackDelaySeconds: 0,
        timeoutFallbackDelaySeconds: 0,
        fallbackModels: nil
    )

    private static func makeSuccessResponse(polished: String) throws -> HTTPResponseData {
        let innerJSON = """
        {
          "raw_transcript": "\(polished)",
          "polished_text": "\(polished)",
          "detected_languages": ["zh-TW"]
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
        let data = try JSONSerialization.data(withJSONObject: envelope)
        return HTTPResponseData(statusCode: 200, data: data)
    }

    private func sampleRequest() -> TranscriptionRequest {
        TranscriptionRequest(audioData: Data("audio".utf8), audioFormat: .m4a, apiKey: "valid-key")
    }

    func testTransient503RetriesSilentlyOnSameModelAndSucceeds() async throws {
        let client = ScriptedHTTPClient(responses: [
            .success(HTTPResponseData(statusCode: 503, data: Data("{\"error\":{\"message\":\"Overloaded\"}}".utf8))),
            .success(try Self.makeSuccessResponse(polished: "第一次重試就成功。"))
        ])
        let provider = GeminiAudioProvider(
            model: "gemini-3.5-flash-lite",
            httpClient: client
        ).withResiliencePolicy(Self.fastPolicy)

        let result = try await provider.transcribe(sampleRequest())
        XCTAssertEqual(result.polishedText, "第一次重試就成功。")

        let captured = await client.capturedRequests
        XCTAssertEqual(captured.count, 2)
        XCTAssertTrue(captured[0].url?.absoluteString.contains("gemini-3.5-flash-lite:generateContent") == true)
        XCTAssertTrue(captured[1].url?.absoluteString.contains("gemini-3.5-flash-lite:generateContent") == true)
    }

    func testRepeated503FallsBackToGemini25FlashLiteWithZeroThinkingBudget() async throws {
        let unavailable = HTTPResponseData(
            statusCode: 503,
            data: Data("{\"error\":{\"code\":503,\"status\":\"UNAVAILABLE\"}}".utf8)
        )
        let client = ScriptedHTTPClient(responses: [
            .success(unavailable),
            .success(unavailable),
            .success(try Self.makeSuccessResponse(polished: "備援模型成功。"))
        ])
        let provider = GeminiAudioProvider(
            model: "gemini-3.5-flash-lite",
            httpClient: client
        ).withResiliencePolicy(Self.fastPolicy)

        let result = try await provider.transcribe(sampleRequest())
        XCTAssertEqual(result.polishedText, "備援模型成功。")

        let captured = await client.capturedRequests
        XCTAssertEqual(captured.count, 3)
        XCTAssertTrue(captured[0].url?.absoluteString.contains("gemini-3.5-flash-lite:generateContent") == true)
        XCTAssertTrue(captured[1].url?.absoluteString.contains("gemini-3.5-flash-lite:generateContent") == true)
        XCTAssertTrue(captured[2].url?.absoluteString.contains("gemini-2.5-flash-lite:generateContent") == true)

        let fallbackBody = try XCTUnwrap(captured[2].httpBody)
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: fallbackBody) as? [String: Any])
        let genConfig = try XCTUnwrap(json["generationConfig"] as? [String: Any])
        let thinking = try XCTUnwrap(genConfig["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(thinking["thinkingBudget"] as? Int, 0)
    }

    func testTimeoutImmediatelyFallsBackWithoutRetryingHungPrimaryModel() async throws {
        let client = ScriptedHTTPClient(responses: [
            .failure(URLError(.timedOut)),
            .success(try Self.makeSuccessResponse(polished: "逾時後備援成功。"))
        ])
        let provider = GeminiAudioProvider(
            model: "gemini-3.6-flash",
            httpClient: client
        ).withResiliencePolicy(Self.fastPolicy)

        let result = try await provider.transcribe(sampleRequest())
        XCTAssertEqual(result.polishedText, "逾時後備援成功。")

        let captured = await client.capturedRequests
        XCTAssertEqual(captured.count, 2)
        XCTAssertTrue(captured[0].url?.absoluteString.contains("gemini-3.6-flash:generateContent") == true)
        XCTAssertTrue(captured[1].url?.absoluteString.contains("gemini-2.5-flash-lite:generateContent") == true)
    }

    func testUnsupportedMinimalThinking400AutoDowngradesToLow() async throws {
        let unsupportedMinimal = HTTPResponseData(
            statusCode: 400,
            data: Data(
                "{\"error\":{\"code\":400,\"message\":\"Thinking level MINIMAL is not supported for this model.\"}}"
                    .utf8
            )
        )
        let client = ScriptedHTTPClient(responses: [
            .success(unsupportedMinimal),
            .success(try Self.makeSuccessResponse(polished: "自動改用 low 成功。"))
        ])
        let provider = GeminiAudioProvider(
            model: "gemini-3.8-flash",
            httpClient: client
        ).withResiliencePolicy(Self.fastPolicy)

        let result = try await provider.transcribe(sampleRequest())
        XCTAssertEqual(result.polishedText, "自動改用 low 成功。")

        let captured = await client.capturedRequests
        XCTAssertEqual(captured.count, 2)

        let firstBody = try XCTUnwrap(captured[0].httpBody)
        let firstJSON = try XCTUnwrap(JSONSerialization.jsonObject(with: firstBody) as? [String: Any])
        let firstGen = try XCTUnwrap(firstJSON["generationConfig"] as? [String: Any])
        let firstThinking = try XCTUnwrap(firstGen["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(firstThinking["thinkingLevel"] as? String, "minimal")

        let secondBody = try XCTUnwrap(captured[1].httpBody)
        let secondJSON = try XCTUnwrap(JSONSerialization.jsonObject(with: secondBody) as? [String: Any])
        let secondGen = try XCTUnwrap(secondJSON["generationConfig"] as? [String: Any])
        let secondThinking = try XCTUnwrap(secondGen["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(secondThinking["thinkingLevel"] as? String, "low")
    }

    func testNonTransientErrorsFailFastWithoutInFlightRetry() async {
        let client = ScriptedHTTPClient(responses: [
            .success(HTTPResponseData(statusCode: 401, data: Data("Unauthorized".utf8)))
        ])
        let provider = GeminiAudioProvider(
            model: "gemini-3.5-flash-lite",
            httpClient: client
        ).withResiliencePolicy(Self.fastPolicy)

        do {
            _ = try await provider.transcribe(sampleRequest())
            XCTFail("Expected authInvalid error")
        } catch let error as TranscriptionError {
            XCTAssertEqual(error.kind, .authInvalid)
        } catch {
            XCTFail("Unexpected error: \(error)")
        }

        let captured = await client.capturedRequests
        XCTAssertEqual(captured.count, 1)
    }
}
