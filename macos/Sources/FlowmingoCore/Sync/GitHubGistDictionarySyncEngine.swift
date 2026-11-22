import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Single-flight GitHub Secret Gist sync engine for Flowmingo's cross-platform personal dictionary.
public actor GitHubGistDictionarySyncEngine {
    private let vault: RecordingVaulting
    private let httpClient: HTTPClient
    private let nowProvider: @Sendable () -> Date
    private var inFlightTask: Task<DictionarySyncResult, Error>?

    public init(
        vault: RecordingVaulting,
        httpClient: HTTPClient = URLSessionHTTPClient(),
        nowProvider: @escaping @Sendable () -> Date = { Date() }
    ) {
        self.vault = vault
        self.httpClient = httpClient
        self.nowProvider = nowProvider
    }

    public func sync(
        configuration: GistSyncConfiguration,
        forcePull: Bool = false
    ) async throws -> DictionarySyncResult {
        if let existingTask = inFlightTask {
            return try await existingTask.value
        }

        let task = Task {
            try await self.performSync(configuration: configuration, forcePull: forcePull)
        }
        inFlightTask = task
        defer {
            inFlightTask = nil
        }
        return try await task.value
    }

    private func performSync(
        configuration: GistSyncConfiguration,
        forcePull: Bool
    ) async throws -> DictionarySyncResult {
        let token = configuration.token.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !token.isEmpty else {
            throw DictionarySyncError(kind: .missingToken, message: "GitHub token is empty")
        }

        let context = try await loadSyncContext(token: token, configuration: configuration, forcePull: forcePull)
        let configuredGistId = configuration.gistId?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if !configuredGistId.isEmpty {
            return try await pullMergeAndPush(gistId: configuredGistId, context: context)
        }
        if let discoveredId = try await discoverExistingGistId(context: context) {
            let discoveredConfig = GistSyncConfiguration(
                token: context.configuration.token,
                gistId: discoveredId,
                lastETag: nil,
                apiBaseURLString: context.configuration.apiBaseURLString,
                gistFileName: context.configuration.gistFileName,
                gistDescription: context.configuration.gistDescription,
                timeoutSeconds: context.configuration.timeoutSeconds
            )
            let discoveredContext = SyncContext(
                token: context.token,
                configuration: discoveredConfig,
                localEntries: context.localEntries,
                hasPendingLocal: context.hasPendingLocal,
                forcePull: context.forcePull
            )
            return try await pullMergeAndPush(gistId: discoveredId, context: discoveredContext)
        }
        return try await createNewSecretGist(context: context)
    }

    private func loadSyncContext(
        token: String,
        configuration: GistSyncConfiguration,
        forcePull: Bool
    ) async throws -> SyncContext {
        do {
            let localEntries = try await vault.fetchAllDictionaryEntriesIncludingDeleted()
            let hasPendingLocal = try await vault.hasPendingDictionarySync()
            return SyncContext(
                token: token,
                configuration: configuration,
                localEntries: localEntries,
                hasPendingLocal: hasPendingLocal,
                forcePull: forcePull
            )
        } catch {
            throw DictionarySyncError(kind: .storageError, message: error.localizedDescription)
        }
    }

    private func discoverExistingGistId(context: SyncContext) async throws -> String? {
        let endpoint = "\(trimmedBaseURL(context.configuration.apiBaseURLString))/gists?per_page=100"
        let request = try buildRequest(urlString: endpoint, method: "GET", context: context)
        let response = try await sendRequest(request)
        guard (200...299).contains(response.statusCode) else {
            throw Self.mapHTTPStatus(response)
        }

        let gists: [GitHubGistSummary]
        do {
            gists = try DictionarySyncCodec.makeGistDecoder().decode([GitHubGistSummary].self, from: response.data)
        } catch {
            throw DictionarySyncError(
                kind: .invalidResponse,
                message: "Failed to decode GitHub gist list: \(error.localizedDescription)"
            )
        }

        let matching = gists.filter { $0.files[context.configuration.gistFileName] != nil }
        let preferred = matching.sorted { lhs, rhs in
            if lhs.isPublic != rhs.isPublic {
                return !lhs.isPublic
            }
            let lhsTime = lhs.updatedAt?.timeIntervalSince1970 ?? 0
            let rhsTime = rhs.updatedAt?.timeIntervalSince1970 ?? 0
            return lhsTime > rhsTime
        }
        return preferred.first?.id
    }

    private func createNewSecretGist(context: SyncContext) async throws -> DictionarySyncResult {
        let config = context.configuration
        let mergeResult = DictionarySyncMerger.merge(local: context.localEntries, remote: [])
        let jsonContent = try DictionarySyncCodec.encodeEntries(mergeResult.mergedEntries)
        let payload = GitHubCreateGistPayload(
            description: config.gistDescription,
            isPublic: false,
            files: [config.gistFileName: GitHubGistFileUpdate(content: jsonContent)]
        )
        let body = try JSONEncoder().encode(payload)
        let endpoint = "\(trimmedBaseURL(config.apiBaseURLString))/gists"
        let request = try buildRequest(urlString: endpoint, method: "POST", context: context, body: body)

        let response = try await sendRequest(request)
        guard (200...299).contains(response.statusCode) else {
            throw Self.mapHTTPStatus(response)
        }

        let created: GitHubGistSummary
        do {
            created = try DictionarySyncCodec.makeGistDecoder().decode(GitHubGistSummary.self, from: response.data)
        } catch {
            throw DictionarySyncError(
                kind: .invalidResponse,
                message: "Failed to decode created gist response: \(error.localizedDescription)"
            )
        }

        try await persistMergedEntries(mergeResult.mergedEntries)
        let activeCount = mergeResult.mergedEntries.filter { $0.deletedAt == nil }.count
        return DictionarySyncResult(
            gistId: created.id,
            eTag: response.headerValue(for: "ETag"),
            activeEntryCount: activeCount,
            totalEntryCount: mergeResult.mergedEntries.count,
            didPullRemoteChanges: false,
            didPushLocalChanges: true,
            skippedDueToNotModified: false,
            createdNewGist: true,
            syncedAt: nowProvider()
        )
    }

    private func pullMergeAndPush(gistId: String, context: SyncContext) async throws -> DictionarySyncResult {
        let config = context.configuration
        let shouldUseETag = !context.forcePull && !context.hasPendingLocal
        let conditionalETag = shouldUseETag
            ? config.lastETag?.trimmingCharacters(in: .whitespacesAndNewlines)
            : nil

        let endpoint = "\(trimmedBaseURL(config.apiBaseURLString))/gists/\(gistId)"
        let getRequest = try buildRequest(
            urlString: endpoint,
            method: "GET",
            context: context,
            ifNoneMatch: conditionalETag
        )
        let getResponse = try await sendRequest(getRequest)

        if getResponse.statusCode == 304 {
            return makeNotModifiedResult(gistId: gistId, response: getResponse, context: context)
        }
        guard (200...299).contains(getResponse.statusCode) else {
            throw Self.mapHTTPStatus(getResponse)
        }

        let remoteEntries = try await decodeRemoteGistEntries(from: getResponse.data, context: context)
        return try await applyMergeAndPush(
            gistId: gistId,
            remoteEntries: remoteEntries,
            initialETag: getResponse.headerValue(for: "ETag") ?? config.lastETag,
            context: context
        )
    }

    private func makeNotModifiedResult(
        gistId: String,
        response: HTTPResponseData,
        context: SyncContext
    ) -> DictionarySyncResult {
        let activeCount = context.localEntries.filter { $0.deletedAt == nil }.count
        return DictionarySyncResult(
            gistId: gistId,
            eTag: response.headerValue(for: "ETag") ?? context.configuration.lastETag,
            activeEntryCount: activeCount,
            totalEntryCount: context.localEntries.count,
            didPullRemoteChanges: false,
            didPushLocalChanges: false,
            skippedDueToNotModified: true,
            createdNewGist: false,
            syncedAt: nowProvider()
        )
    }

    private func applyMergeAndPush(
        gistId: String,
        remoteEntries: [DictionaryEntry],
        initialETag: String?,
        context: SyncContext
    ) async throws -> DictionarySyncResult {
        let mergeResult = DictionarySyncMerger.merge(local: context.localEntries, remote: remoteEntries)
        var latestETag = initialETag

        if mergeResult.shouldPushToRemote {
            latestETag = try await pushMergedEntries(
                mergeResult.mergedEntries,
                gistId: gistId,
                context: context
            ) ?? latestETag
        }

        if mergeResult.hasRemoteChangesForLocal || context.hasPendingLocal || mergeResult.shouldPushToRemote {
            try await persistMergedEntries(mergeResult.mergedEntries)
        }

        let activeCount = mergeResult.mergedEntries.filter { $0.deletedAt == nil }.count
        return DictionarySyncResult(
            gistId: gistId,
            eTag: latestETag,
            activeEntryCount: activeCount,
            totalEntryCount: mergeResult.mergedEntries.count,
            didPullRemoteChanges: mergeResult.hasRemoteChangesForLocal,
            didPushLocalChanges: mergeResult.shouldPushToRemote,
            skippedDueToNotModified: false,
            createdNewGist: false,
            syncedAt: nowProvider()
        )
    }

    private func decodeRemoteGistEntries(
        from data: Data,
        context: SyncContext
    ) async throws -> [DictionaryEntry] {
        let gist: GitHubGistSummary
        do {
            gist = try DictionarySyncCodec.makeGistDecoder().decode(GitHubGistSummary.self, from: data)
        } catch {
            throw DictionarySyncError(
                kind: .invalidResponse,
                message: "Failed to decode gist payload: \(error.localizedDescription)"
            )
        }

        guard let file = gist.files[context.configuration.gistFileName] else {
            return []
        }

        let rawContent = try await resolveGistFileContent(file, context: context)
        let trimmed = rawContent.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return []
        }

        do {
            return try DictionarySyncCodec.decodeEntries(from: Data(trimmed.utf8))
        } catch {
            throw DictionarySyncError(
                kind: .invalidResponse,
                message: "Failed to decode \(context.configuration.gistFileName): \(error.localizedDescription)"
            )
        }
    }

    private func resolveGistFileContent(
        _ file: GitHubGistFile,
        context: SyncContext
    ) async throws -> String {
        if file.truncated == true, let rawURL = file.rawURL, !rawURL.isEmpty {
            let rawRequest = try buildRequest(urlString: rawURL, method: "GET", context: context)
            let rawResponse = try await sendRequest(rawRequest)
            guard (200...299).contains(rawResponse.statusCode) else {
                throw Self.mapHTTPStatus(rawResponse)
            }
            guard let text = String(bytes: rawResponse.data, encoding: .utf8) else {
                throw DictionarySyncError(kind: .invalidResponse, message: "Truncated gist content was not UTF-8")
            }
            return text
        }
        return file.content ?? ""
    }

    private func pushMergedEntries(
        _ entries: [DictionaryEntry],
        gistId: String,
        context: SyncContext
    ) async throws -> String? {
        let config = context.configuration
        let jsonContent = try DictionarySyncCodec.encodeEntries(entries)
        let payload = GitHubUpdateGistPayload(
            description: nil,
            files: [config.gistFileName: GitHubGistFileUpdate(content: jsonContent)]
        )
        let body = try JSONEncoder().encode(payload)
        let endpoint = "\(trimmedBaseURL(config.apiBaseURLString))/gists/\(gistId)"
        let patchRequest = try buildRequest(urlString: endpoint, method: "PATCH", context: context, body: body)

        let patchResponse = try await sendRequest(patchRequest)
        guard (200...299).contains(patchResponse.statusCode) else {
            throw Self.mapHTTPStatus(patchResponse)
        }
        return patchResponse.headerValue(for: "ETag")
    }

    private func persistMergedEntries(_ entries: [DictionaryEntry]) async throws {
        do {
            for entry in entries {
                try await vault.upsertDictionaryEntry(entry)
            }
        } catch {
            throw DictionarySyncError(kind: .storageError, message: error.localizedDescription)
        }
    }

    private func sendRequest(_ request: URLRequest) async throws -> HTTPResponseData {
        do {
            return try await httpClient.send(request)
        } catch {
            throw Self.mapTransportError(error)
        }
    }
}

extension GitHubGistDictionarySyncEngine {
    private func buildRequest(
        urlString: String,
        method: String,
        context: SyncContext,
        ifNoneMatch: String? = nil,
        body: Data? = nil
    ) throws -> URLRequest {
        guard let url = URL(string: urlString) else {
            throw DictionarySyncError(kind: .unknown, message: "Invalid GitHub Gist URL: \(urlString)")
        }

        var request = URLRequest(url: url)
        request.httpMethod = method
        request.timeoutInterval = context.configuration.timeoutSeconds
        request.setValue("Bearer \(context.token)", forHTTPHeaderField: "Authorization")
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("2022-11-28", forHTTPHeaderField: "X-GitHub-Api-Version")
        request.setValue("Flowmingo", forHTTPHeaderField: "User-Agent")
        if let ifNoneMatch, !ifNoneMatch.isEmpty {
            request.setValue(ifNoneMatch, forHTTPHeaderField: "If-None-Match")
        }
        if let body {
            request.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
            request.httpBody = body
        }
        return request
    }

    private func trimmedBaseURL(_ raw: String) -> String {
        raw.hasSuffix("/") ? String(raw.dropLast()) : raw
    }

    public static func mapHTTPStatus(_ response: HTTPResponseData) -> DictionarySyncError {
        let bodyText = response.data.isEmpty ? nil : String(bytes: response.data, encoding: .utf8)
        let snippet = bodyText.map { String($0.prefix(240)) } ?? "HTTP \(response.statusCode)"
        let lowerBody = (bodyText ?? "").lowercased()

        switch response.statusCode {
        case 401:
            return DictionarySyncError(kind: .authInvalid, message: snippet, httpStatusCode: 401)
        case 403:
            let remaining = response.headerValue(for: "X-RateLimit-Remaining")
            let retryAfter = response.headerValue(for: "Retry-After")
            if remaining == "0" || retryAfter != nil || lowerBody.contains("rate limit") {
                return DictionarySyncError(kind: .rateLimited, message: snippet, httpStatusCode: 403)
            }
            return DictionarySyncError(kind: .authInvalid, message: snippet, httpStatusCode: 403)
        case 404:
            return DictionarySyncError(kind: .gistNotFound, message: snippet, httpStatusCode: 404)
        case 429:
            return DictionarySyncError(kind: .rateLimited, message: snippet, httpStatusCode: 429)
        case 500...599:
            return DictionarySyncError(kind: .serverError, message: snippet, httpStatusCode: response.statusCode)
        default:
            return DictionarySyncError(kind: .unknown, message: snippet, httpStatusCode: response.statusCode)
        }
    }

    public static func mapTransportError(_ error: Error) -> DictionarySyncError {
        if let syncError = error as? DictionarySyncError {
            return syncError
        }
        if let urlError = error as? URLError {
            switch urlError.code {
            case .timedOut:
                return DictionarySyncError(kind: .timeout, message: urlError.localizedDescription)
            case .notConnectedToInternet,
                 .networkConnectionLost,
                 .cannotFindHost,
                 .cannotConnectToHost,
                 .dnsLookupFailed,
                 .dataNotAllowed:
                return DictionarySyncError(kind: .networkOffline, message: urlError.localizedDescription)
            default:
                return DictionarySyncError(kind: .unknown, message: urlError.localizedDescription)
            }
        }
        return DictionarySyncError(kind: .unknown, message: error.localizedDescription)
    }
}

private struct SyncContext: Sendable {
    let token: String
    let configuration: GistSyncConfiguration
    let localEntries: [DictionaryEntry]
    let hasPendingLocal: Bool
    let forcePull: Bool
}
