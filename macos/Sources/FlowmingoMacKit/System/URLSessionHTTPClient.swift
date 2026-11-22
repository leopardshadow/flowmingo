#if os(macOS)
import FlowmingoCore
import Foundation
import os

/// macOS URLSession-backed HTTP client configured to fail fast when offline
/// so Flowmingo's ProactiveRetryPolicy can immediately schedule retries.
public final class MacURLSessionHTTPClient: HTTPClient, Sendable {
    private let session: URLSession

    public init(requestTimeout: TimeInterval = 45, resourceTimeout: TimeInterval = 60) {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.waitsForConnectivity = false
        configuration.timeoutIntervalForRequest = requestTimeout
        configuration.timeoutIntervalForResource = resourceTimeout
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        self.session = URLSession(configuration: configuration)
    }

    public func send(_ request: URLRequest) async throws -> HTTPResponseData {
        let (data, response) = try await session.data(for: request)
        guard let httpResponse = response as? HTTPURLResponse else {
            throw TranscriptionError(kind: .invalidResponse, message: "Missing HTTPURLResponse")
        }
        return HTTPResponseData(
            statusCode: httpResponse.statusCode,
            data: data,
            headers: HTTPResponseData.extractHeaders(from: httpResponse)
        )
    }

    /// Lightweight API key and model verification against Gemini's model metadata endpoint.
    public func testGeminiConnection(apiKey: String, model: String) async throws -> String {
        let trimmedKey = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedKey.isEmpty else {
            throw TranscriptionError(kind: .authInvalid, message: "請先輸入 Gemini API Key。")
        }

        let trimmedModel = model.trimmingCharacters(in: .whitespacesAndNewlines)
        let targetModel = trimmedModel.isEmpty ? GeminiAudioProvider.defaultModel : trimmedModel
        let endpoint = "\(GeminiAudioProvider.defaultBaseURLString)/v1beta/models/\(targetModel)"
        guard let url = URL(string: endpoint) else {
            throw TranscriptionError(kind: .unknown, message: "無效的模型名稱：\(targetModel)")
        }

        var request = URLRequest(url: url)
        request.httpMethod = "GET"
        request.timeoutInterval = 15
        request.setValue(trimmedKey, forHTTPHeaderField: "x-goog-api-key")

        let response: HTTPResponseData
        do {
            response = try await send(request)
        } catch {
            throw GeminiAudioProvider.mapTransportError(error)
        }

        guard (200...299).contains(response.statusCode) else {
            let body = response.data.isEmpty ? nil : String(bytes: response.data, encoding: .utf8)
            throw GeminiAudioProvider.mapHTTPStatus(response.statusCode, responseBody: body)
        }

        return "連線成功（\(targetModel)）"
    }
}

/// Thread-safe TranscriptionProvider wrapper allowing live Gemini model switching from Settings.
public final class DynamicGeminiProvider: TranscriptionProvider, Sendable {
    private let modelLock: OSAllocatedUnfairLock<String>
    private let httpClient: HTTPClient
    private let promptBuilder: PromptBuilder

    public var providerId: String {
        "gemini-flash"
    }

    public init(
        initialModel: String = GeminiAudioProvider.defaultModel,
        httpClient: HTTPClient = MacURLSessionHTTPClient(),
        promptBuilder: PromptBuilder = PromptBuilder()
    ) {
        self.modelLock = OSAllocatedUnfairLock(initialState: initialModel)
        self.httpClient = httpClient
        self.promptBuilder = promptBuilder
    }

    public func updateModel(_ model: String) {
        let trimmed = model.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return
        }
        modelLock.withLock { state in
            state = trimmed
        }
    }

    public func currentModel() -> String {
        modelLock.withLock { $0 }
    }

    public func transcribe(_ request: TranscriptionRequest) async throws -> TranscriptionResult {
        let activeModel = currentModel()
        let provider = GeminiAudioProvider(
            model: activeModel,
            promptBuilder: promptBuilder,
            httpClient: httpClient
        )
        return try await provider.transcribe(request)
    }
}
#endif
