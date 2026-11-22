import FlowmingoCore
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest

final class GitHubGistDictionarySyncResilienceTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private func makeVault() throws -> SQLiteRecordingVault {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-gist-resilience-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        return try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("flowmingo.sqlite"),
            recordingsDirectoryURL: root.appendingPathComponent("recordings", isDirectory: true)
        )
    }

    func testHTTP401And403NonRateLimitMapToAuthInvalidAndPreservePendingEntries() async throws {
        let vault = try makeVault()
        let pending = DictionaryEntry(term: "PendingAuth", syncStatus: .pendingUpload)
        try await vault.upsertDictionaryEntry(pending)

        for statusCode in [401, 403] {
            let client = StubGistHTTPClient { _ in
                HTTPResponseData(statusCode: statusCode, data: Data("{\"message\":\"Bad credentials\"}".utf8))
            }
            let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
            let config = GistSyncConfiguration(token: "bad-token", gistId: "gist-auth")

            do {
                _ = try await engine.sync(configuration: config)
                XCTFail("Expected authInvalid error for HTTP \(statusCode)")
            } catch let error as DictionarySyncError {
                XCTAssertEqual(error.kind, .authInvalid)
                XCTAssertFalse(error.kind.isRetryable)
                XCTAssertEqual(error.httpStatusCode, statusCode)
            }

            let stillPending = try await vault.hasPendingDictionarySync()
            XCTAssertTrue(stillPending)
        }
    }

    func testHTTP404MapsToGistNotFoundAndPreservesPendingEntries() async throws {
        let vault = try makeVault()
        try await vault.upsertDictionaryEntry(DictionaryEntry(term: "KeepMe", syncStatus: .pendingUpload))

        let client = StubGistHTTPClient { _ in
            HTTPResponseData(statusCode: 404, data: Data("{\"message\":\"Not Found\"}".utf8))
        }
        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let config = GistSyncConfiguration(token: "ghp_valid", gistId: "missing-gist-id")

        do {
            _ = try await engine.sync(configuration: config)
            XCTFail("Expected gistNotFound error for HTTP 404")
        } catch let error as DictionarySyncError {
            XCTAssertEqual(error.kind, .gistNotFound)
            XCTAssertFalse(error.kind.isRetryable)
            XCTAssertEqual(error.httpStatusCode, 404)
        }

        let stillPending = try await vault.hasPendingDictionarySync()
        XCTAssertTrue(stillPending)
    }

    func testRateLimitServerErrorAndOfflineMapToRetryableAndPreservePendingEntries() async throws {
        let vault = try makeVault()
        try await vault.upsertDictionaryEntry(DictionaryEntry(term: "OfflineSafe", syncStatus: .pendingUpload))

        let cases: [(Result<HTTPResponseData, Error>, DictionarySyncErrorKind)] = [
            (.success(HTTPResponseData(statusCode: 429, data: Data("Too Many Requests".utf8))), .rateLimited),
            (
                .success(HTTPResponseData(
                    statusCode: 403,
                    data: Data("API rate limit exceeded".utf8),
                    headers: ["X-RateLimit-Remaining": "0"]
                )),
                .rateLimited
            ),
            (.success(HTTPResponseData(statusCode: 503, data: Data("Service Unavailable".utf8))), .serverError),
            (.failure(URLError(.notConnectedToInternet)), .networkOffline),
            (.failure(URLError(.timedOut)), .timeout)
        ]

        for (outcome, expectedKind) in cases {
            let client = StubGistHTTPClient { _ in
                try outcome.get()
            }
            let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
            let config = GistSyncConfiguration(token: "ghp_valid", gistId: "gist-retry")

            do {
                _ = try await engine.sync(configuration: config)
                XCTFail("Expected \(expectedKind) error")
            } catch let error as DictionarySyncError {
                XCTAssertEqual(error.kind, expectedKind)
                XCTAssertTrue(error.kind.isRetryable)
            }

            let stillPending = try await vault.hasPendingDictionarySync()
            XCTAssertTrue(stillPending)
        }
    }

    func testRemoteTombstonePropagatesToLocalAndExcludesFromActiveList() async throws {
        let vault = try makeVault()
        let entryId = UUID()
        let created = Date(timeIntervalSince1970: 1_700_000_000)
        let localActive = DictionaryEntry(
            id: entryId,
            term: "WillBeDeletedRemotely",
            enabled: true,
            createdAt: created,
            updatedAt: Date(timeIntervalSince1970: 1_700_000_010),
            deletedAt: nil,
            syncStatus: .synced
        )
        try await vault.upsertDictionaryEntry(localActive)

        let remoteDeleted = DictionaryEntry(
            id: entryId,
            term: "WillBeDeletedRemotely",
            enabled: false,
            createdAt: created,
            updatedAt: Date(timeIntervalSince1970: 1_700_000_050),
            deletedAt: Date(timeIntervalSince1970: 1_700_000_050),
            syncStatus: .synced
        )
        let gistData = try GistTestFixtures.gistJSON(id: "gist-del", entries: [remoteDeleted])

        let client = StubGistHTTPClient { request in
            XCTAssertEqual(request.httpMethod, "GET")
            return HTTPResponseData(statusCode: 200, data: gistData, headers: ["ETag": "\"etag-del\""])
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let result = try await engine.sync(configuration: GistSyncConfiguration(token: "ghp_ok", gistId: "gist-del"))

        XCTAssertTrue(result.didPullRemoteChanges)
        XCTAssertFalse(result.didPushLocalChanges)
        XCTAssertEqual(result.activeEntryCount, 0)

        let active = try await vault.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertTrue(active.isEmpty)
        let allRows = try await vault.fetchAllDictionaryEntriesIncludingDeleted()
        XCTAssertEqual(allRows.count, 1)
        XCTAssertNotNil(allRows.first?.deletedAt)
    }

    func testConcurrentSyncCallsCoalesceViaSingleFlightLock() async throws {
        let vault = try makeVault()
        let gistData = try GistTestFixtures.gistJSON(id: "gist-sf", entries: [])
        let client = StubGistHTTPClient { _ in
            try await Task.sleep(for: .milliseconds(80))
            return HTTPResponseData(statusCode: 200, data: gistData, headers: ["ETag": "\"etag-sf\""])
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let config = GistSyncConfiguration(token: "ghp_sf", gistId: "gist-sf")

        async let first = engine.sync(configuration: config)
        async let second = engine.sync(configuration: config)
        async let third = engine.sync(configuration: config)

        let results = try await [first, second, third]
        XCTAssertEqual(results.count, 3)
        XCTAssertEqual(Set(results.map(\.gistId)), ["gist-sf"])

        let requests = await client.requests
        XCTAssertEqual(requests.count, 1)
    }
}
