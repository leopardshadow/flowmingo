import FlowmingoCore
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest

private actor StubWireHTTPClient: HTTPClient {
    private(set) var capturedRequests: [URLRequest] = []
    private var handler: @Sendable (URLRequest) async throws -> HTTPResponseData

    init(handler: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData) {
        self.handler = handler
    }

    func setHandler(_ newHandler: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData) {
        handler = newHandler
    }

    func send(_ request: URLRequest) async throws -> HTTPResponseData {
        capturedRequests.append(request)
        return try await handler(request)
    }
}

final class EndToEndPipelineTests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    fileprivate struct E2EStack {
        let rootURL: URL
        let dbURL: URL
        let recordingsDir: URL
        let vault: SQLiteRecordingVault
        let capture: MockAudioCapture
        let compressor: MockAudioCompressor
        let focus: MockFocusDetector
        let inserter: MockTextInserter
        let apiKey: MockAPIKeyProvider
        let clock: MockClock
        let httpClient: StubWireHTTPClient
        let provider: GeminiAudioProvider
        let coordinator: DictationCoordinator
    }

    private struct TempVaultPaths {
        let root: URL
        let dbURL: URL
        let recordingsDir: URL
    }

    private func makeTempDirectory() -> TempVaultPaths {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-e2e-\(UUID().uuidString)", isDirectory: true)
        tempRootURL = root
        let dbURL = root.appendingPathComponent("flowmingo.sqlite")
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        return TempVaultPaths(root: root, dbURL: dbURL, recordingsDir: recordingsDir)
    }

    private func makeStack(
        rootURL: URL,
        dbURL: URL,
        recordingsDir: URL,
        focusContext: FocusContext = FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"),
        httpHandler: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData
    ) throws -> E2EStack {
        let vault = try SQLiteRecordingVault(databaseURL: dbURL, recordingsDirectoryURL: recordingsDir)
        let capture = MockAudioCapture()
        let compressor = MockAudioCompressor()
        let focus = MockFocusDetector(focus: focusContext)
        let inserter = MockTextInserter()
        let apiKey = MockAPIKeyProvider(apiKey: "e2e-gemini-api-key")
        let clock = MockClock()
        let httpClient = StubWireHTTPClient(handler: httpHandler)
        let provider = GeminiAudioProvider(
            model: "gemini-2.5-flash",
            promptBuilder: PromptBuilder(),
            httpClient: httpClient
        ).withResiliencePolicy(.disabled)
        let dependencies = DictationCoordinatorDependencies(
            vault: vault,
            provider: provider,
            audioCapture: capture,
            audioCompressor: compressor,
            focusDetector: focus,
            textInserter: inserter,
            apiKeyProvider: apiKey,
            clock: clock,
            retryPolicy: ProactiveRetryPolicy()
        )
        let coordinator = DictationCoordinator(dependencies: dependencies)
        return E2EStack(
            rootURL: rootURL,
            dbURL: dbURL,
            recordingsDir: recordingsDir,
            vault: vault,
            capture: capture,
            compressor: compressor,
            focus: focus,
            inserter: inserter,
            apiKey: apiKey,
            clock: clock,
            httpClient: httpClient,
            provider: provider,
            coordinator: coordinator
        )
    }

    private static func makeGeminiWireResponse(
        rawTranscript: String,
        polishedText: String,
        detectedLanguages: [String] = ["zh-TW", "en"],
        thoughtText: String? = nil
    ) throws -> HTTPResponseData {
        let innerPayload: [String: Any] = [
            "raw_transcript": rawTranscript,
            "polished_text": polishedText,
            "detected_languages": detectedLanguages
        ]
        let innerBytes = try JSONSerialization.data(withJSONObject: innerPayload)
        guard let innerString = String(bytes: innerBytes, encoding: .utf8) else {
            throw NSError(domain: "EndToEndPipelineTests", code: 1)
        }

        var parts: [[String: Any]] = []
        if let thoughtText {
            parts.append(["thought": true, "text": thoughtText])
        }
        parts.append(["text": innerString])

        let envelope: [String: Any] = [
            "candidates": [
                [
                    "content": [
                        "parts": parts
                    ]
                ]
            ]
        ]
        let responseBytes = try JSONSerialization.data(withJSONObject: envelope)
        return HTTPResponseData(statusCode: 200, data: responseBytes)
    }

    func testFullEndToEndDictationPipelineWithPersonalDictionaryAndThoughtPart() async throws {
        let dirs = makeTempDirectory()
        let expectedRaw = "呃使用 GRDB 跟 Right Option 來做 Flowmingo 錄音"
        let expectedPolished = "使用 GRDB 與 Right Option 開發 Flowmingo 錄音功能。"
        let stack = try makeStack(rootURL: dirs.root, dbURL: dirs.dbURL, recordingsDir: dirs.recordingsDir) { _ in
            try Self.makeGeminiWireResponse(
                rawTranscript: expectedRaw,
                polishedText: expectedPolished,
                thoughtText: "Internal chain-of-thought reasoning that must be skipped."
            )
        }

        try await seedPersonalDictionary(in: stack.vault)

        try await stack.coordinator.handleHotkey(.rightOptionDown(timestamp: 10.0))
        try await stack.coordinator.handleHotkey(.rightOptionUp(timestamp: 10.12))
        let maybeActiveId = await stack.coordinator.activeRecordId
        let recordId = try XCTUnwrap(maybeActiveId)

        try await exerciseSilentWatchdogTransitions(coordinator: stack.coordinator, recordId: recordId)

        try await stack.coordinator.handleHotkey(.rightOptionDown(timestamp: 15.0))
        try await stack.coordinator.handleHotkey(.rightOptionUp(timestamp: 15.10))

        let compressedBytes = await stack.compressor.compressedBytes
        let requests = await stack.httpClient.capturedRequests
        XCTAssertEqual(requests.count, 1)
        try assertGeminiWireRequestPayload(requests[0], expectedM4ABytes: compressedBytes)

        let fetchedSaved = try await stack.vault.fetchRecording(id: recordId)
        let saved = try XCTUnwrap(fetchedSaved)
        XCTAssertEqual(saved.status, .completed)
        XCTAssertEqual(saved.rawTranscript, expectedRaw)
        XCTAssertEqual(saved.polishedText, expectedPolished)
        XCTAssertEqual(saved.audioFormat, .m4a)
        XCTAssertEqual(saved.audioRelativePath, "\(recordId.uuidString).m4a")

        let m4aURL = dirs.recordingsDir.appendingPathComponent("\(recordId.uuidString).m4a")
        let cafURL = dirs.recordingsDir.appendingPathComponent("\(recordId.uuidString).caf")
        let tmpURL = dirs.recordingsDir.appendingPathComponent("\(recordId.uuidString).tmp.m4a")
        XCTAssertTrue(FileManager.default.fileExists(atPath: m4aURL.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: cafURL.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: tmpURL.path))

        let pastedTexts = await stack.inserter.pastedTexts
        XCTAssertEqual(pastedTexts, [expectedPolished])
    }

    func testFullProcessRestartCrashRecoveryAndNetworkReconnectE2E() async throws {
        let dirs = makeTempDirectory()
        let crashedIds = try await simulateCrashedFirstProcess(
            rootURL: dirs.root,
            dbURL: dirs.dbURL,
            recordingsDir: dirs.recordingsDir
        )

        let stack2 = try makeStack(rootURL: dirs.root, dbURL: dirs.dbURL, recordingsDir: dirs.recordingsDir) { _ in
            try Self.makeGeminiWireResponse(
                rawTranscript: "崩潰修復後補轉錄",
                polishedText: "崩潰修復後已成功補轉錄。",
                detectedLanguages: ["zh-TW"]
            )
        }

        let report = try await stack2.coordinator.bootstrap()
        XCTAssertEqual(
            Set(report.rescuedRecordingIds),
            Set([crashedIds.recordingId, crashedIds.pendingId, crashedIds.transcribingId])
        )
        XCTAssertTrue(report.corruptedRecordingIds.isEmpty)
        XCTAssertEqual(report.orphanRecordingIds.count, 1)

        let recovered = await stack2.coordinator.handleNetworkBecameReachable()
        XCTAssertEqual(recovered.count, 4)

        let expectedAllIds = Set(report.rescuedRecordingIds + report.orphanRecordingIds)
        for recordId in expectedAllIds {
            let fetchedRow = try await stack2.vault.fetchRecording(id: recordId)
            let row = try XCTUnwrap(fetchedRow)
            XCTAssertEqual(row.status, .completed)
            XCTAssertEqual(row.polishedText, "崩潰修復後已成功補轉錄。")
            XCTAssertEqual(row.audioFormat, .m4a)
            let relPath = try XCTUnwrap(row.audioRelativePath)
            let audioURL = dirs.recordingsDir.appendingPathComponent(relPath)
            XCTAssertTrue(FileManager.default.fileExists(atPath: audioURL.path))
        }

        let pasted = await stack2.inserter.pastedTexts
        XCTAssertTrue(pasted.isEmpty, "Crash-recovered delayed retries must NEVER auto-paste")

        let events = await stack2.coordinator.deliveryEvents
        let delayedIds = Set(events.compactMap { event -> UUID? in
            if case .showDelayedNotification(let rec) = event {
                return rec.id
            }
            return nil
        })
        XCTAssertEqual(delayedIds, expectedAllIds)
    }

    func testZeroAudioLossStressE2EAcross200MixedIterations() async throws {
        let dirs = makeTempDirectory()
        let stack = try makeStack(rootURL: dirs.root, dbURL: dirs.dbURL, recordingsDir: dirs.recordingsDir) { _ in
            try Self.makeGeminiWireResponse(rawTranscript: "壓力測試", polishedText: "壓力測試完成。")
        }

        var expectedSurvivingCount = 0
        for iteration in 0..<200 {
            let survived = try await runStressIteration(iteration, stack: stack)
            if survived {
                expectedSurvivingCount += 1
            }
        }

        await stack.httpClient.setHandler { _ in
            try Self.makeGeminiWireResponse(rawTranscript: "補送恢復", polishedText: "補送恢復完成。")
        }
        _ = await stack.coordinator.handleNetworkBecameReachable()

        let allRecords = try await stack.vault.fetchRecordings()
        XCTAssertEqual(allRecords.count, expectedSurvivingCount)
        XCTAssertGreaterThan(expectedSurvivingCount, 150)

        for record in allRecords {
            XCTAssertEqual(record.status, .completed, "Record \(record.id) failed to recover cleanly")
            let relPath = try XCTUnwrap(record.audioRelativePath)
            let fileURL = dirs.recordingsDir.appendingPathComponent(relPath)
            XCTAssertTrue(FileManager.default.fileExists(atPath: fileURL.path))
            let attrs = try FileManager.default.attributesOfItem(atPath: fileURL.path)
            let size = (attrs[.size] as? NSNumber)?.int64Value ?? 0
            XCTAssertGreaterThan(size, 0)
        }

        let events = await stack.coordinator.deliveryEvents
        let copyPopupCount = events.filter { event in
            if case .showCopyPopup = event {
                return true
            }
            return false
        }.count
        XCTAssertEqual(copyPopupCount, 25, "Expected 25 no-input-field iterations to emit showCopyPopup")

        let diskFiles = try FileManager.default.contentsOfDirectory(
            at: dirs.recordingsDir,
            includingPropertiesForKeys: nil
        )
        XCTAssertEqual(diskFiles.count, expectedSurvivingCount)
        XCTAssertFalse(diskFiles.contains { $0.lastPathComponent.contains(".tmp.") })
    }
}

private extension EndToEndPipelineTests {
    struct CrashedRecordIDs {
        let recordingId: UUID
        let pendingId: UUID
        let transcribingId: UUID
    }

    func seedPersonalDictionary(in vault: SQLiteRecordingVault) async throws {
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥", "flow mingo"], note: "App name")
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "GRDB", hints: ["G R D B"])
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Right Option", hints: ["右 option"])
        )
    }

    func exerciseSilentWatchdogTransitions(coordinator: DictationCoordinator, recordId: UUID) async throws {
        let silence = Array(repeating: Float(0.0), count: 160)
        let speech = Array(repeating: Float(0.35), count: 160)

        _ = await coordinator.ingestAudioLevel(samples: silence, timestamp: 10.2)
        _ = await coordinator.ingestAudioLevel(samples: silence, timestamp: 13.3)
        let warnedHUD = await coordinator.hudState
        XCTAssertEqual(
            warnedHUD,
            .recording(recordId: recordId, micDeviceName: "MacBook Pro Microphone", silentWarning: true)
        )

        _ = await coordinator.ingestAudioLevel(samples: speech, timestamp: 13.6)
        let clearedHUD = await coordinator.hudState
        XCTAssertEqual(
            clearedHUD,
            .recording(recordId: recordId, micDeviceName: "MacBook Pro Microphone", silentWarning: false)
        )
    }

    func assertGeminiWireRequestPayload(_ urlRequest: URLRequest, expectedM4ABytes: Data) throws {
        XCTAssertEqual(urlRequest.httpMethod, "POST")
        XCTAssertEqual(urlRequest.value(forHTTPHeaderField: "x-goog-api-key"), "e2e-gemini-api-key")

        let bodyData = try XCTUnwrap(urlRequest.httpBody)
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: bodyData) as? [String: Any])

        let systemInstruction = try XCTUnwrap(json["systemInstruction"] as? [String: Any])
        let systemParts = try XCTUnwrap(systemInstruction["parts"] as? [[String: Any]])
        let systemText = try XCTUnwrap(systemParts.first?["text"] as? String)
        XCTAssertTrue(systemText.contains("Flowmingo"))
        XCTAssertTrue(systemText.contains("GRDB"))
        XCTAssertTrue(systemText.contains("Right Option"))

        let contents = try XCTUnwrap(json["contents"] as? [[String: Any]])
        let userParts = try XCTUnwrap(contents.first?["parts"] as? [[String: Any]])
        let inlinePart = try XCTUnwrap(userParts.first(where: { $0["inlineData"] != nil }))
        let inlineData = try XCTUnwrap(inlinePart["inlineData"] as? [String: Any])
        XCTAssertEqual(inlineData["mimeType"] as? String, "audio/mp4")
        XCTAssertEqual(inlineData["data"] as? String, expectedM4ABytes.base64EncodedString())

        let genConfig = try XCTUnwrap(json["generationConfig"] as? [String: Any])
        let thinkingConfig = try XCTUnwrap(genConfig["thinkingConfig"] as? [String: Any])
        XCTAssertEqual(thinkingConfig["thinkingBudget"] as? Int, 0)
        let schema = try XCTUnwrap(genConfig["responseSchema"] as? [String: Any])
        XCTAssertEqual(schema["type"] as? String, "OBJECT")
        let required = try XCTUnwrap(schema["required"] as? [String])
        XCTAssertTrue(required.contains("raw_transcript"))
        XCTAssertTrue(required.contains("polished_text"))
    }

    func simulateCrashedFirstProcess(
        rootURL: URL,
        dbURL: URL,
        recordingsDir: URL
    ) async throws -> CrashedRecordIDs {
        let stack1 = try makeStack(rootURL: rootURL, dbURL: dbURL, recordingsDir: recordingsDir) { _ in
            throw URLError(.notConnectedToInternet)
        }

        let activeRecord = try await stack1.coordinator.startRecording()

        let pendingId = UUID()
        let pendingPath = "\(pendingId.uuidString).caf"
        try Data("crashed-pending-audio-bytes".utf8)
            .write(to: recordingsDir.appendingPathComponent(pendingPath))
        try await stack1.vault.insertRecording(
            RecordingRecord(
                id: pendingId,
                status: .recordedPending,
                audioRelativePath: pendingPath,
                audioFormat: .caf,
                audioSizeBytes: 27
            )
        )

        let transcribingId = UUID()
        let transcribingPath = "\(transcribingId.uuidString).caf"
        try Data("crashed-transcribing-audio-bytes".utf8)
            .write(to: recordingsDir.appendingPathComponent(transcribingPath))
        try await stack1.vault.insertRecording(
            RecordingRecord(
                id: transcribingId,
                status: .transcribing,
                audioRelativePath: transcribingPath,
                audioFormat: .caf,
                audioSizeBytes: 32
            )
        )

        try Data("orphan-audio-never-committed".utf8)
            .write(to: recordingsDir.appendingPathComponent("orphan-\(UUID().uuidString).caf"))

        return CrashedRecordIDs(
            recordingId: activeRecord.id,
            pendingId: pendingId,
            transcribingId: transcribingId
        )
    }

    func runStressIteration(_ iteration: Int, stack: E2EStack) async throws -> Bool {
        let scenario = iteration % 8
        stack.clock.advance(by: 5.0)
        await stack.capture.setNextStopDuration(3.0)
        await stack.focus.setFocus(FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes"))

        switch scenario {
        case 0:
            try await configureSuccessHandler(stack, raw: "成功 \(iteration)", polished: "成功 \(iteration)。")
            return try await recordAndAssertStatus(stack, expected: .completed)
        case 1:
            await stack.httpClient.setHandler { _ in throw URLError(.notConnectedToInternet) }
            return try await recordAndAssertStatus(stack, expected: .retryingScheduled)
        case 2:
            await stack.httpClient.setHandler { _ in
                HTTPResponseData(statusCode: 429, data: Data("{\"error\":{\"message\":\"Too many requests\"}}".utf8))
            }
            return try await recordAndAssertStatus(stack, expected: .retryingScheduled)
        case 3:
            await stack.httpClient.setHandler { _ in
                HTTPResponseData(statusCode: 500, data: Data("{\"error\":{\"message\":\"Internal error\"}}".utf8))
            }
            return try await recordAndAssertStatus(stack, expected: .retryingScheduled)
        case 4:
            await stack.capture.setNextStopDuration(1.1)
            _ = try await stack.coordinator.startRecording()
            try await stack.coordinator.cancelRecording()
            return false
        case 5:
            await stack.capture.setNextStopDuration(3.4)
            let started = try await stack.coordinator.startRecording()
            try await stack.coordinator.cancelRecording()
            try await configureSuccessHandler(stack, raw: "補轉取消 \(iteration)", polished: "補轉取消 \(iteration)。")
            let recovered = try await stack.coordinator.transcribeCancelled(id: started.id)
            XCTAssertEqual(recovered.status, .completed)
            return true
        case 6:
            await stack.focus.setFocus(FocusContext(isTextInputFocused: false, appBundleId: "com.apple.finder"))
            try await configureSuccessHandler(stack, raw: "無輸入框 \(iteration)", polished: "無輸入框 \(iteration)。")
            return try await recordAndAssertStatus(stack, expected: .completed)
        default:
            try await configureSuccessHandler(stack, raw: "批次恢復 \(iteration)", polished: "批次恢復 \(iteration)。")
            _ = await stack.coordinator.handleNetworkBecameReachable()
            return try await recordAndAssertStatus(stack, expected: .completed)
        }
    }

    func configureSuccessHandler(_ stack: E2EStack, raw: String, polished: String) async throws {
        await stack.httpClient.setHandler { _ in
            try Self.makeGeminiWireResponse(rawTranscript: raw, polishedText: polished)
        }
    }

    func recordAndAssertStatus(_ stack: E2EStack, expected: RecordingStatus) async throws -> Bool {
        _ = try await stack.coordinator.startRecording()
        let result = try await stack.coordinator.stopRecordingAndTranscribe()
        XCTAssertEqual(result.status, expected)
        return true
    }
}
