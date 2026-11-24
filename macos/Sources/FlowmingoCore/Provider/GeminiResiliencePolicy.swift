import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Controls foreground silent fast-retry and automatic fallback model switching
/// when Gemini returns transient 5xx/429 overloads or times out.
public struct GeminiResiliencePolicy: Sendable, Equatable {
    public let sameModelRetryDelaysSeconds: [TimeInterval]
    public let fallbackDelaySeconds: TimeInterval
    public let timeoutFallbackDelaySeconds: TimeInterval
    public let fallbackModels: [String]?

    public static let `default` = GeminiResiliencePolicy()

    public static let disabled = GeminiResiliencePolicy(
        sameModelRetryDelaysSeconds: [],
        fallbackDelaySeconds: 0,
        timeoutFallbackDelaySeconds: 0,
        fallbackModels: []
    )

    public init(
        sameModelRetryDelaysSeconds: [TimeInterval] = [0.4],
        fallbackDelaySeconds: TimeInterval = 0.8,
        timeoutFallbackDelaySeconds: TimeInterval = 0.2,
        fallbackModels: [String]? = nil
    ) {
        self.sameModelRetryDelaysSeconds = sameModelRetryDelaysSeconds
        self.fallbackDelaySeconds = fallbackDelaySeconds
        self.timeoutFallbackDelaySeconds = timeoutFallbackDelaySeconds
        self.fallbackModels = fallbackModels
    }

    public func resolvedFallbackModels(for primaryModel: String) -> [String] {
        let normalizedPrimary = primaryModel
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        if let explicit = fallbackModels {
            return explicit
                .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty && $0.lowercased() != normalizedPrimary }
        }
        return Self.defaultFallbackModels(for: primaryModel)
    }

    public static func defaultFallbackModels(for primaryModel: String) -> [String] {
        let normalizedPrimary = primaryModel
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .lowercased()
        if normalizedPrimary == "gemini-2.5-flash-lite" {
            return ["gemini-3.5-flash-lite"]
        }
        return ["gemini-2.5-flash-lite"]
    }
}

extension GeminiAudioProvider {
    public func transcribe(_ request: TranscriptionRequest) async throws -> TranscriptionResult {
        var lastError: TranscriptionError

        do {
            return try await sendAttempt(for: request, targetModel: model)
        } catch let error as TranscriptionError {
            lastError = error
        }

        guard Self.isInFlightRetryable(lastError) else {
            throw lastError
        }

        if lastError.kind != .timeout {
            if let recovered = try await retryPrimaryModel(for: request, lastError: &lastError) {
                return recovered
            }
        }

        if let recovered = try await tryFallbackModels(for: request, lastError: &lastError) {
            return recovered
        }

        throw lastError
    }

    private func retryPrimaryModel(
        for request: TranscriptionRequest,
        lastError: inout TranscriptionError
    ) async throws -> TranscriptionResult? {
        for delay in resiliencePolicy.sameModelRetryDelaysSeconds {
            try await Self.sleepSeconds(delay)
            do {
                return try await sendAttempt(for: request, targetModel: model)
            } catch let error as TranscriptionError {
                lastError = error
                guard Self.isInFlightRetryable(lastError) else {
                    throw lastError
                }
                if lastError.kind == .timeout {
                    break
                }
            }
        }
        return nil
    }

    private func tryFallbackModels(
        for request: TranscriptionRequest,
        lastError: inout TranscriptionError
    ) async throws -> TranscriptionResult? {
        let fallbacks = resiliencePolicy.resolvedFallbackModels(for: model)
        for fallbackModel in fallbacks {
            let delay = lastError.kind == .timeout
                ? resiliencePolicy.timeoutFallbackDelaySeconds
                : resiliencePolicy.fallbackDelaySeconds
            try await Self.sleepSeconds(delay)
            do {
                return try await sendAttempt(for: request, targetModel: fallbackModel)
            } catch let error as TranscriptionError {
                lastError = error
                guard Self.isInFlightRetryable(lastError) else {
                    throw lastError
                }
            }
        }
        return nil
    }

    private func sendAttempt(
        for request: TranscriptionRequest,
        targetModel: String
    ) async throws -> TranscriptionResult {
        do {
            return try await sendSingleRequest(
                for: request,
                targetModel: targetModel,
                forceLowThinking: false
            )
        } catch let error as TranscriptionError
            where error.httpStatusCode == 400
                && Self.isUnsupportedMinimalThinkingBody(error.message.lowercased()) {
            return try await sendSingleRequest(
                for: request,
                targetModel: targetModel,
                forceLowThinking: true
            )
        }
    }

    private func sendSingleRequest(
        for request: TranscriptionRequest,
        targetModel: String,
        forceLowThinking: Bool
    ) async throws -> TranscriptionResult {
        let startTime = Date()
        let urlRequest = try buildURLRequest(
            for: request,
            targetModel: targetModel,
            forceLowThinking: forceLowThinking
        )

        let response: HTTPResponseData
        do {
            response = try await httpClient.send(urlRequest)
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            throw Self.mapTransportError(error)
        }

        let latencyMs = Int(Date().timeIntervalSince(startTime) * 1000.0)
        guard (200...299).contains(response.statusCode) else {
            let bodyText = response.data.isEmpty ? nil : String(bytes: response.data, encoding: .utf8)
            throw Self.mapHTTPStatus(response.statusCode, responseBody: bodyText)
        }

        return try parseResponse(data: response.data, latencyMs: latencyMs)
    }

    private static func isInFlightRetryable(_ error: TranscriptionError) -> Bool {
        switch error.kind {
        case .serverError, .rateLimited, .timeout:
            return true
        case .networkOffline, .authInvalid, .quotaExceeded, .audioCorrupted, .invalidResponse, .unknown:
            return false
        }
    }

    private static func isUnsupportedMinimalThinkingBody(_ lowerBody: String) -> Bool {
        let mentionsThinking = lowerBody.contains("thinking")
        let mentionsRejection = lowerBody.contains("minimal")
            || lowerBody.contains("not supported")
            || lowerBody.contains("unsupported")
        return mentionsThinking && mentionsRejection
    }

    private static func sleepSeconds(_ seconds: TimeInterval) async throws {
        guard seconds > 0 else {
            return
        }
        let nanoseconds = UInt64(seconds * 1_000_000_000.0)
        try await Task.sleep(nanoseconds: nanoseconds)
    }
}
