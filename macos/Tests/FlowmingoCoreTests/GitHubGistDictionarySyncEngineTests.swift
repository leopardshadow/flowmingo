import CSQLite
import FlowmingoCore
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest

actor StubGistHTTPClient: HTTPClient {
    private(set) var requests: [URLRequest] = []
    private var handler: @Sendable (URLRequest) async throws -> HTTPResponseData

    init(handler: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData) {
        self.handler = handler
    }

    func setHandler(_ next: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData) {
        handler = next
    }

    func send(_ request: URLRequest) async throws -> HTTPResponseData {
        requests.append(request)
        return try await handler(request)
    }
}

enum GistTestFixtures {
    static func gistJSON(id: String, entries: [DictionaryEntry], isPublic: Bool = false) throws -> Data {
        let encodedEntries = try DictionarySyncCodec.encodeEntries(entries)
        let escapedBytes = try JSONEncoder().encode(encodedEntries)
        let escapedLiteral = try XCTUnwrap(String(bytes: escapedBytes, encoding: .utf8))
        let json = """
            {
              "id": "\(id)",
              "public": \(isPublic ? "true" : "false"),
              "updated_at": "2026-11-22T12:00:00Z",
              "files": {
                "flowmingo-dictionary.json": {
                  "filename": "flowmingo-dictionary.json",
                  "content": \(escapedLiteral)
                }
              }
            }
            """
        return Data(json.utf8)
    }

    static let discoveryListJSON = Data("""
        [
          {
            "id": "public-newer",
            "public": true,
            "updated_at": "2026-11-22T12:00:00Z",
            "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
          },
          {
            "id": "secret-older",
            "public": false,
            "updated_at": "2026-11-20T12:00:00Z",
            "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
          },
          {
            "id": "secret-newest",
            "public": false,
            "updated_at": "2026-11-22T11:00:00Z",
            "files": { "flowmingo-dictionary.json": { "filename": "flowmingo-dictionary.json" } }
          }
        ]
        """.utf8)
}

final class GitHubGistDictionarySyncEngineTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private func makeTempPaths() -> (dbURL: URL, recordingsDir: URL) {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-gist-sync-tests-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        return (
            root.appendingPathComponent("flowmingo.sqlite"),
            root.appendingPathComponent("recordings", isDirectory: true)
        )
    }

    private func makeVault() throws -> SQLiteRecordingVault {
        let paths = makeTempPaths()
        return try SQLiteRecordingVault(databaseURL: paths.dbURL, recordingsDirectoryURL: paths.recordingsDir)
    }

    func testLegacyDatabaseWithoutDeletedAtMigratesIdempotentlyAndPreservesRows() async throws {
        let paths = makeTempPaths()
        try FileManager.default.createDirectory(
            at: paths.dbURL.deletingLastPathComponent(),
            withIntermediateDirectories: true
        )

        let legacyId = UUID()
        try seedLegacyDatabase(at: paths.dbURL, entryId: legacyId)

        // Open twice to confirm idempotency of ALTER TABLE migration
        let vault1 = try SQLiteRecordingVault(databaseURL: paths.dbURL, recordingsDirectoryURL: paths.recordingsDir)
        let loaded1 = try await vault1.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertEqual(loaded1.map(\.id), [legacyId])
        XCTAssertNil(loaded1.first?.deletedAt)

        let vault2 = try SQLiteRecordingVault(databaseURL: paths.dbURL, recordingsDirectoryURL: paths.recordingsDir)
        try await vault2.deleteDictionaryEntry(id: legacyId)
        let activeAfterDelete = try await vault2.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertTrue(activeAfterDelete.isEmpty)
        let allIncludingDeleted = try await vault2.fetchAllDictionaryEntriesIncludingDeleted()
        XCTAssertEqual(allIncludingDeleted.count, 1)
        XCTAssertNotNil(allIncludingDeleted.first?.deletedAt)
        XCTAssertEqual(allIncludingDeleted.first?.syncStatus, .pendingUpload)
    }

    func testSoftDeleteExcludesEntryFromFetchAndPromptBuilderWhileKeepingTombstone() async throws {
        let vault = try makeVault()
        let kept = DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥"], enabled: true, syncStatus: .pendingUpload)
        let removed = DictionaryEntry(term: "DeprecatedTerm", hints: ["舊詞"], enabled: true, syncStatus: .pendingUpload)

        try await vault.upsertDictionaryEntry(kept)
        try await vault.upsertDictionaryEntry(removed)
        try await vault.deleteDictionaryEntry(id: removed.id)

        let active = try await vault.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertEqual(active.map(\.id), [kept.id])

        let enabledOnly = try await vault.fetchDictionaryEntries(enabledOnly: true)
        XCTAssertEqual(enabledOnly.map(\.id), [kept.id])

        let allWithDeleted = try await vault.fetchAllDictionaryEntriesIncludingDeleted()
        XCTAssertEqual(allWithDeleted.count, 2)
        let tombstone = try XCTUnwrap(allWithDeleted.first(where: { $0.id == removed.id }))
        XCTAssertNotNil(tombstone.deletedAt)
        XCTAssertFalse(tombstone.enabled)
        XCTAssertEqual(tombstone.syncStatus, .pendingUpload)

        let prompt = PromptBuilder().buildSystemPrompt(dictionary: allWithDeleted)
        XCTAssertTrue(prompt.contains("Flowmingo"))
        XCTAssertFalse(prompt.contains("DeprecatedTerm"))
    }

    func testAutoDiscoveryPrefersMostRecentSecretGistAndPullsEntries() async throws {
        let vault = try makeVault()
        let remoteEntry = DictionaryEntry(
            term: "Kubernetes",
            hints: ["庫伯內提斯"],
            enabled: true,
            createdAt: Date(timeIntervalSince1970: 1_700_000_000),
            updatedAt: Date(timeIntervalSince1970: 1_700_000_010),
            syncStatus: .synced
        )
        let getGistData = try GistTestFixtures.gistJSON(id: "secret-newest", entries: [remoteEntry])

        let client = StubGistHTTPClient { request in
            let path = request.url?.path ?? ""
            if request.httpMethod == "GET" && path == "/gists" {
                return HTTPResponseData(statusCode: 200, data: GistTestFixtures.discoveryListJSON)
            }
            if request.httpMethod == "GET" && path == "/gists/secret-newest" {
                return HTTPResponseData(
                    statusCode: 200,
                    data: getGistData,
                    headers: ["ETag": "\"etag-secret-1\""]
                )
            }
            XCTFail("Unexpected request: \(request.httpMethod ?? "") \(path)")
            return HTTPResponseData(statusCode: 500, data: Data())
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let result = try await engine.sync(configuration: GistSyncConfiguration(token: "ghp_test_token"))

        XCTAssertEqual(result.gistId, "secret-newest")
        XCTAssertEqual(result.eTag, "\"etag-secret-1\"")
        XCTAssertFalse(result.createdNewGist)
        XCTAssertTrue(result.didPullRemoteChanges)
        XCTAssertFalse(result.didPushLocalChanges)
        XCTAssertEqual(result.activeEntryCount, 1)

        let stored = try await vault.fetchDictionaryEntries(enabledOnly: false)
        XCTAssertEqual(stored.map(\.term), ["Kubernetes"])
        let requests = await client.requests
        XCTAssertEqual(requests.count, 2)
        XCTAssertEqual(requests.first?.value(forHTTPHeaderField: "Authorization"), "Bearer ghp_test_token")
        XCTAssertEqual(requests.first?.value(forHTTPHeaderField: "X-GitHub-Api-Version"), "2022-11-28")
        XCTAssertEqual(requests.first?.value(forHTTPHeaderField: "User-Agent"), "Flowmingo")
    }

    func testAutoCreateSecretGistSetsPublicFalseAndMarksLocalEntriesSynced() async throws {
        let vault = try makeVault()
        let entry = DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥"], syncStatus: .pendingUpload)
        try await vault.upsertDictionaryEntry(entry)

        let createdData = try GistTestFixtures.gistJSON(id: "created-secret-gist-99", entries: [entry])
        let client = StubGistHTTPClient { request in
            let path = request.url?.path ?? ""
            if request.httpMethod == "GET" && path == "/gists" {
                return HTTPResponseData(statusCode: 200, data: Data("[]".utf8))
            }
            if request.httpMethod == "POST" && path == "/gists" {
                return HTTPResponseData(
                    statusCode: 201,
                    data: createdData,
                    headers: ["ETag": "\"etag-created-1\""]
                )
            }
            XCTFail("Unexpected request: \(request.httpMethod ?? "") \(path)")
            return HTTPResponseData(statusCode: 500, data: Data())
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let result = try await engine.sync(configuration: GistSyncConfiguration(token: "ghp_create"))

        XCTAssertEqual(result.gistId, "created-secret-gist-99")
        XCTAssertTrue(result.createdNewGist)
        XCTAssertTrue(result.didPushLocalChanges)
        XCTAssertEqual(result.eTag, "\"etag-created-1\"")
        let hasPendingAfter = try await vault.hasPendingDictionarySync()
        XCTAssertFalse(hasPendingAfter)

        let requests = await client.requests
        let postRequest = try XCTUnwrap(requests.first(where: { $0.httpMethod == "POST" }))
        let postBody = try XCTUnwrap(postRequest.httpBody)
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: postBody) as? [String: Any])
        XCTAssertEqual(json["public"] as? Bool, false)
        XCTAssertEqual(json["description"] as? String, GistSyncConfiguration.defaultGistDescription)
    }

    func testConditionalETag304NotModifiedSkipsWritesAndPatchWhenNoPendingLocalChanges() async throws {
        let vault = try makeVault()
        let syncedEntry = DictionaryEntry(term: "Swift", syncStatus: .synced)
        try await vault.upsertDictionaryEntry(syncedEntry)

        let client = StubGistHTTPClient { request in
            XCTAssertEqual(request.httpMethod, "GET")
            XCTAssertEqual(request.value(forHTTPHeaderField: "If-None-Match"), "\"etag-v1\"")
            return HTTPResponseData(statusCode: 304, data: Data(), headers: ["ETag": "\"etag-v1\""])
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let config = GistSyncConfiguration(token: "ghp_etag", gistId: "gist-123", lastETag: "\"etag-v1\"")
        let result = try await engine.sync(configuration: config, forcePull: false)

        XCTAssertTrue(result.skippedDueToNotModified)
        XCTAssertFalse(result.didPullRemoteChanges)
        XCTAssertFalse(result.didPushLocalChanges)
        XCTAssertEqual(result.eTag, "\"etag-v1\"")
        let requests = await client.requests
        XCTAssertEqual(requests.count, 1)
    }

    func testTenRapidLocalEditsBatchedIntoSinglePatchRequestOnSync() async throws {
        let vault = try makeVault()
        let baseDate = Date(timeIntervalSince1970: 1_700_000_000)

        for idx in 1...10 {
            let entry = DictionaryEntry(
                term: "Term\(idx)",
                hints: ["alias\(idx)"],
                createdAt: baseDate.addingTimeInterval(Double(idx)),
                updatedAt: baseDate.addingTimeInterval(Double(idx)),
                syncStatus: .pendingUpload
            )
            try await vault.upsertDictionaryEntry(entry)
        }

        let emptyGistData = try GistTestFixtures.gistJSON(id: "gist-batch-1", entries: [])
        let client = StubGistHTTPClient { request in
            if request.httpMethod == "GET" {
                XCTAssertNil(request.value(forHTTPHeaderField: "If-None-Match"))
                return HTTPResponseData(statusCode: 200, data: emptyGistData, headers: ["ETag": "\"etag-before\""])
            }
            if request.httpMethod == "PATCH" {
                return HTTPResponseData(
                    statusCode: 200,
                    data: emptyGistData,
                    headers: ["ETag": "\"etag-after-batch\""]
                )
            }
            XCTFail("Unexpected HTTP method: \(request.httpMethod ?? "")")
            return HTTPResponseData(statusCode: 500, data: Data())
        }

        let engine = GitHubGistDictionarySyncEngine(vault: vault, httpClient: client)
        let config = GistSyncConfiguration(token: "ghp_batch", gistId: "gist-batch-1", lastETag: "\"etag-before\"")
        let result = try await engine.sync(configuration: config, forcePull: false)

        XCTAssertTrue(result.didPushLocalChanges)
        XCTAssertEqual(result.activeEntryCount, 10)
        XCTAssertEqual(result.eTag, "\"etag-after-batch\"")
        let hasPendingAfter = try await vault.hasPendingDictionarySync()
        XCTAssertFalse(hasPendingAfter)

        let requests = await client.requests
        let patchRequests = requests.filter { $0.httpMethod == "PATCH" }
        XCTAssertEqual(patchRequests.count, 1)

        let patchBody = try XCTUnwrap(patchRequests.first?.httpBody)
        let patchObject = try XCTUnwrap(JSONSerialization.jsonObject(with: patchBody) as? [String: Any])
        let files = try XCTUnwrap(patchObject["files"] as? [String: [String: String]])
        let content = try XCTUnwrap(files["flowmingo-dictionary.json"]?["content"])
        let pushedEntries = try DictionarySyncCodec.decodeEntries(from: Data(content.utf8))
        XCTAssertEqual(pushedEntries.count, 10)
    }

    private func seedLegacyDatabase(at dbURL: URL, entryId: UUID) throws {
        var dbHandle: OpaquePointer?
        let openCode = sqlite3_open_v2(
            dbURL.path,
            &dbHandle,
            SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE,
            nil
        )
        XCTAssertEqual(openCode, SQLITE_OK)
        let db = try XCTUnwrap(dbHandle)
        defer { sqlite3_close(db) }

        let legacySQL = """
            CREATE TABLE dictionary_entries (
                id TEXT PRIMARY KEY NOT NULL,
                term TEXT NOT NULL,
                hints TEXT NOT NULL DEFAULT '[]',
                note TEXT,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at REAL NOT NULL,
                updated_at REAL NOT NULL,
                sync_status TEXT NOT NULL DEFAULT 'localOnly'
            );
            INSERT INTO dictionary_entries (
                id, term, hints, note, enabled, created_at, updated_at, sync_status
            ) VALUES (
                '\(entryId.uuidString)', 'Flowmingo', '["佛羅明哥"]', 'Legacy',
                1, 1700000000, 1700000000, 'localOnly'
            );
            """
        XCTAssertEqual(sqlite3_exec(db, legacySQL, nil, nil, nil), SQLITE_OK)
    }
}
