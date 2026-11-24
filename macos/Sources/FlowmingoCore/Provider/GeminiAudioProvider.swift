import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct TranscriptionRequest: Sendable, Equatable {
    public let audioData: Data
    public let audioFormat: AudioFormat
    public let dictionaryEntries: [DictionaryEntry]
    public let apiKey: String

    public init(
        audioData: Data,
        audioFormat: AudioFormat,
        dictionaryEntries: [DictionaryEntry] = [],
        apiKey: String
    ) {
        self.audioData = audioData
        self.audioFormat = audioFormat
        self.dictionaryEntries = dictionaryEntries
        self.apiKey = apiKey
    }
}

public protocol TranscriptionProvider: Sendable {
    var providerId: String { get }
    func transcribe(_ request: TranscriptionRequest) async throws -> TranscriptionResult
}

public struct HTTPResponseData: Sendable, Equatable {
    public let statusCode: Int
    public let data: Data
    public let headers: [String: String]

    public init(statusCode: Int, data: Data, headers: [String: String] = [:]) {
        self.statusCode = statusCode
        self.data = data
        self.headers = headers
    }

    public func headerValue(for name: String) -> String? {
        let lowerName = name.lowercased()
        for (key, value) in headers where key.lowercased() == lowerName {
            return value
        }
        return nil
    }

    public static func extractHeaders(from response: HTTPURLResponse) -> [String: String] {
        var result: [String: String] = [:]
        for (key, value) in response.allHeaderFields {
            result[String(describing: key)] = String(describing: value)
        }
        return result
    }
}

public protocol HTTPClient: Sendable {
    func send(_ request: URLRequest) async throws -> HTTPResponseData
}

public struct URLSessionHTTPClient: HTTPClient {
    private let session: URLSession

    public init(session: URLSession = .shared) {
        self.session = session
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
}

/// Single-pass multimodal Gemini Flash transcription & writing-polish provider.
public struct GeminiAudioProvider: TranscriptionProvider {
    public static let defaultModel = "gemini-3.5-flash-lite"
    public static let defaultBaseURLString = "https://generativelanguage.googleapis.com"

    public let model: String
    public let baseURLString: String
    public let timeoutSeconds: TimeInterval
    public let disableThinking: Bool
    public let promptBuilder: PromptBuilder
    public private(set) var resiliencePolicy: GeminiResiliencePolicy
    let httpClient: HTTPClient

    public var providerId: String {
        "gemini-flash"
    }

    public init(
        model: String = GeminiAudioProvider.defaultModel,
        baseURLString: String = GeminiAudioProvider.defaultBaseURLString,
        timeoutSeconds: TimeInterval = 45,
        disableThinking: Bool = true,
        promptBuilder: PromptBuilder = PromptBuilder(),
        httpClient: HTTPClient = URLSessionHTTPClient()
    ) {
        self.model = model
        self.baseURLString = baseURLString
        self.timeoutSeconds = timeoutSeconds
        self.disableThinking = disableThinking
        self.promptBuilder = promptBuilder
        self.resiliencePolicy = .default
        self.httpClient = httpClient
    }

    public func withResiliencePolicy(_ policy: GeminiResiliencePolicy) -> GeminiAudioProvider {
        var copy = self
        copy.resiliencePolicy = policy
        return copy
    }

    public func buildURLRequest(for request: TranscriptionRequest) throws -> URLRequest {
        try buildURLRequest(for: request, targetModel: model, forceLowThinking: false)
    }

    func buildURLRequest(
        for request: TranscriptionRequest,
        targetModel: String,
        forceLowThinking: Bool
    ) throws -> URLRequest {
        let trimmedBase = baseURLString.hasSuffix("/") ? String(baseURLString.dropLast()) : baseURLString
        let endpointString = "\(trimmedBase)/v1beta/models/\(targetModel):generateContent"
        guard let endpointURL = URL(string: endpointString) else {
            throw TranscriptionError(kind: .unknown, message: "Invalid Gemini endpoint URL: \(endpointString)")
        }

        let systemPrompt = promptBuilder.buildSystemPrompt(dictionary: request.dictionaryEntries)
        let responseSchema = promptBuilder.buildResponseSchema()
        let base64Audio = request.audioData.base64EncodedString()
        let thinkingConfig = buildThinkingConfig(for: targetModel, forceLowThinking: forceLowThinking)
        let temperature = usesLegacySamplingParameters(for: targetModel) ? 0.1 : nil

        let payload = GeminiGenerateContentRequest(
            systemInstruction: GeminiContent(parts: [GeminiPart(text: systemPrompt)]),
            contents: [
                GeminiContent(
                    role: "user",
                    parts: [
                        GeminiPart(
                            inlineData: GeminiInlineData(
                                mimeType: request.audioFormat.mimeType,
                                data: base64Audio
                            )
                        ),
                        GeminiPart(text: "請依系統規則將此音檔轉錄為原始逐字稿與書面整理結果。")
                    ]
                )
            ],
            generationConfig: GeminiGenerationConfig(
                responseMimeType: "application/json",
                temperature: temperature,
                responseSchema: responseSchema,
                thinkingConfig: thinkingConfig
            )
        )

        var urlRequest = URLRequest(url: endpointURL)
        urlRequest.httpMethod = "POST"
        urlRequest.timeoutInterval = timeoutSeconds
        urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
        urlRequest.setValue(request.apiKey, forHTTPHeaderField: "x-goog-api-key")
        urlRequest.httpBody = try JSONEncoder().encode(payload)
        return urlRequest
    }

    public func parseResponse(data: Data, latencyMs: Int) throws -> TranscriptionResult {
        let envelope: GeminiGenerateContentResponse
        do {
            envelope = try JSONDecoder().decode(GeminiGenerateContentResponse.self, from: data)
        } catch {
            throw TranscriptionError(
                kind: .invalidResponse,
                message: "Failed to decode Gemini response envelope: \(error.localizedDescription)"
            )
        }

        guard let text = envelope.candidates?
            .first?
            .content?
            .parts?
            .first(where: { $0.thought != true && $0.text != nil })?
            .text else {
            throw TranscriptionError(kind: .invalidResponse, message: "Gemini response contained no JSON text payload")
        }
        let innerData = Data(text.utf8)

        let output: GeminiStructuredDictationOutput
        do {
            output = try JSONDecoder().decode(GeminiStructuredDictationOutput.self, from: innerData)
        } catch {
            throw TranscriptionError(
                kind: .invalidResponse,
                message: "Failed to decode structured dictation JSON: \(error.localizedDescription)"
            )
        }

        return TranscriptionResult(
            rawTranscript: output.rawTranscript,
            polishedText: output.polishedText,
            detectedLanguages: output.detectedLanguages,
            providerId: providerId,
            latencyMs: max(0, latencyMs)
        )
    }

    public static func mapHTTPStatus(_ statusCode: Int, responseBody: String? = nil) -> TranscriptionError {
        let snippet = responseBody.map { String($0.prefix(240)) } ?? "HTTP \(statusCode)"
        let lowerBody = (responseBody ?? "").lowercased()

        switch statusCode {
        case 400:
            if isAuthInvalidBody(lowerBody) {
                return TranscriptionError(kind: .authInvalid, message: snippet, httpStatusCode: statusCode)
            }
            if isUnsupportedAudioBody(lowerBody) {
                return TranscriptionError(kind: .audioCorrupted, message: snippet, httpStatusCode: statusCode)
            }
            return TranscriptionError(kind: .invalidResponse, message: snippet, httpStatusCode: statusCode)
        case 401:
            return TranscriptionError(kind: .authInvalid, message: snippet, httpStatusCode: statusCode)
        case 403:
            if isQuotaExhaustedBody(lowerBody) {
                return TranscriptionError(kind: .quotaExceeded, message: snippet, httpStatusCode: statusCode)
            }
            return TranscriptionError(kind: .authInvalid, message: snippet, httpStatusCode: statusCode)
        case 429:
            if isQuotaExhaustedBody(lowerBody) {
                return TranscriptionError(kind: .quotaExceeded, message: snippet, httpStatusCode: statusCode)
            }
            return TranscriptionError(kind: .rateLimited, message: snippet, httpStatusCode: statusCode)
        case 500...599:
            return TranscriptionError(kind: .serverError, message: snippet, httpStatusCode: statusCode)
        default:
            return TranscriptionError(kind: .unknown, message: snippet, httpStatusCode: statusCode)
        }
    }

    public static func mapTransportError(_ error: Error) -> TranscriptionError {
        if let transcriptionError = error as? TranscriptionError {
            return transcriptionError
        }
        if let urlError = error as? URLError {
            switch urlError.code {
            case .timedOut:
                return TranscriptionError(kind: .timeout, message: urlError.localizedDescription)
            case .notConnectedToInternet,
                 .networkConnectionLost,
                 .cannotFindHost,
                 .cannotConnectToHost,
                 .dnsLookupFailed,
                 .dataNotAllowed:
                return TranscriptionError(kind: .networkOffline, message: urlError.localizedDescription)
            default:
                return TranscriptionError(kind: .unknown, message: urlError.localizedDescription)
            }
        }
        return TranscriptionError(kind: .unknown, message: error.localizedDescription)
    }

    private func buildThinkingConfig(
        for targetModel: String,
        forceLowThinking: Bool
    ) -> GeminiThinkingConfig? {
        guard disableThinking else {
            return nil
        }
        let lowerModel = targetModel.lowercased()
        if lowerModel.contains("2.5") || lowerModel.contains("thinking") {
            return GeminiThinkingConfig(thinkingBudget: 0, thinkingLevel: nil)
        }
        if lowerModel.contains("gemini-3") || lowerModel.contains("gemini-4") {
            let level = forceLowThinking ? "low" : "minimal"
            return GeminiThinkingConfig(thinkingBudget: nil, thinkingLevel: level)
        }
        return nil
    }

    private func usesLegacySamplingParameters(for targetModel: String) -> Bool {
        let lowerModel = targetModel.lowercased()
        return lowerModel.contains("gemini-2") || lowerModel.contains("gemini-1")
    }

    private static func isAuthInvalidBody(_ lowerBody: String) -> Bool {
        if lowerBody.contains("api_key_invalid")
            || lowerBody.contains("api key not valid")
            || lowerBody.contains("unauthenticated")
            || lowerBody.contains("permission_denied") {
            return true
        }
        return lowerBody.contains("invalid_argument") && lowerBody.contains("api key")
    }

    private static func isQuotaExhaustedBody(_ lowerBody: String) -> Bool {
        lowerBody.contains("exceeded your current quota")
            || lowerBody.contains("quota exceeded")
            || lowerBody.contains("billing")
            || lowerBody.contains("daily limit")
            || (lowerBody.contains("quota") && lowerBody.contains("project"))
    }

    private static func isUnsupportedAudioBody(_ lowerBody: String) -> Bool {
        lowerBody.contains("unsupported")
            && (lowerBody.contains("mime") || lowerBody.contains("audio") || lowerBody.contains("format"))
    }
}
