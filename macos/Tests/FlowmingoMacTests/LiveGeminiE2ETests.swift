#if os(macOS)
import AVFoundation
import FlowmingoCore
import FlowmingoMacKit
import Foundation
import XCTest

final class LiveGeminiE2ETests: XCTestCase {
    private static let testPhrase = "使用 Swift 開發 Flowmingo，呃，不對，先確認零遺失錄音架構"
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    func testLiveRealAudioToGeminiFlashEndToEnd() async throws {
        let env = ProcessInfo.processInfo.environment
        let rawKey = env["GEMINI_API_KEY"]?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        guard !rawKey.isEmpty else {
            throw XCTSkip("Set GEMINI_API_KEY to run live Gemini E2E test.")
        }

        let envModel = env["GEMINI_MODEL"]?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let selectedModel = envModel.isEmpty ? GeminiAudioProvider.defaultModel : envModel

        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-live-e2e-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        tempRootURL = root

        let spokenCAF = try prepareSpokenCAF(in: root, customAudioPath: env["FLOWMINGO_E2E_AUDIO"])
        let spokenDuration = try readAudioDurationSeconds(at: spokenCAF)
        XCTAssertGreaterThan(spokenDuration, 0.5, "Spoken audio should be at least 0.5s")

        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let coordinator = try await makeLiveCoordinator(
            root: root,
            recordingsDir: recordingsDir,
            spokenCAF: spokenCAF,
            duration: spokenDuration,
            model: selectedModel,
            apiKey: rawKey
        )

        let startedAt = Date()
        let started = try await coordinator.startRecording()
        let completed = try await coordinator.stopRecordingAndTranscribe()
        let wallClockMs = Int(Date().timeIntervalSince(startedAt) * 1_000)

        XCTAssertEqual(
            completed.status,
            .completed,
            "Live Gemini E2E failed: \(completed.errorKind?.rawValue ?? "none") - \(completed.errorMessage ?? "")"
        )
        let rawTranscript = try XCTUnwrap(completed.rawTranscript)
        let polishedText = try XCTUnwrap(completed.polishedText)
        XCTAssertFalse(rawTranscript.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        XCTAssertFalse(polishedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
        XCTAssertEqual(completed.audioFormat, .m4a)

        let m4aURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).m4a")
        let cafURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).caf")
        XCTAssertTrue(FileManager.default.fileExists(atPath: m4aURL.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: cafURL.path))
        let persistedFile = try AVAudioFile(forReading: m4aURL)
        XCTAssertGreaterThan(persistedFile.length, 0)

        print(
            """
            [LiveGeminiE2E] model=\(selectedModel) wallClockMs=\(wallClockMs) \
            providerLatencyMs=\(completed.latencyMs ?? -1)
            [LiveGeminiE2E] raw_transcript : \(rawTranscript)
            [LiveGeminiE2E] polished_text  : \(polishedText)
            """
        )
    }
}

private extension LiveGeminiE2ETests {
    func makeLiveCoordinator(
        root: URL,
        recordingsDir: URL,
        spokenCAF: URL,
        duration: Double,
        model: String,
        apiKey: String
    ) async throws -> DictationCoordinator {
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("flowmingo.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥", "flow mingo"], note: "App name")
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Swift", hints: ["斯威夫特"])
        )

        return DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: GeminiAudioProvider(
                    model: model,
                    httpClient: MacURLSessionHTTPClient()
                ),
                audioCapture: FileBackedCAFAudioCapture(
                    sourceCAFURL: spokenCAF,
                    durationSeconds: duration,
                    micDeviceName: "Live E2E Speech Input"
                ),
                audioCompressor: MacAudioCompressor(),
                focusDetector: MacStubFocusDetector(
                    focus: FocusContext(isTextInputFocused: false, appBundleId: "com.flowmingo.e2e")
                ),
                textInserter: MacStubTextInserter(),
                apiKeyProvider: MacStubAPIKeyProvider(apiKey: apiKey)
            )
        )
    }

    func prepareSpokenCAF(in directory: URL, customAudioPath: String?) throws -> URL {
        let targetCAF = directory.appendingPathComponent("spoken-input.caf")

        if let customPath = customAudioPath?.trimmingCharacters(in: .whitespacesAndNewlines),
           !customPath.isEmpty {
            let sourceURL = URL(fileURLWithPath: customPath)
            guard FileManager.default.fileExists(atPath: sourceURL.path) else {
                throw NSError(domain: "LiveGeminiE2ETests", code: 1, userInfo: [
                    NSLocalizedDescriptionKey: "FLOWMINGO_E2E_AUDIO not found at \(customPath)"
                ])
            }
            if sourceURL.pathExtension.lowercased() == "caf" {
                try FileManager.default.copyItem(at: sourceURL, to: targetCAF)
                return targetCAF
            }
            try transcodeToPCMCAF(from: sourceURL, to: targetCAF)
            return targetCAF
        }

        let voiceCandidates: [[String]] = [
            ["-v", "Meijia", "-o", targetCAF.path, "--data-format=LEI16@16000", Self.testPhrase],
            ["-v", "Tingting", "-o", targetCAF.path, "--data-format=LEI16@16000", Self.testPhrase],
            ["-o", targetCAF.path, "--data-format=LEI16@16000", Self.testPhrase]
        ]

        for arguments in voiceCandidates {
            try? FileManager.default.removeItem(at: targetCAF)
            if runSay(arguments: arguments) == 0,
               FileManager.default.fileExists(atPath: targetCAF.path) {
                let generatedSize = (try? MacAudioSynthesis.fileSizeBytes(at: targetCAF)) ?? 0
                if generatedSize > 0 {
                    return targetCAF
                }
            }
        }

        throw NSError(domain: "LiveGeminiE2ETests", code: 2, userInfo: [
            NSLocalizedDescriptionKey: "Failed to synthesize speech via /usr/bin/say"
        ])
    }

    func runSay(arguments: [String]) -> Int32 {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/say")
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        do {
            try process.run()
            process.waitUntilExit()
            return process.terminationStatus
        } catch {
            return -1
        }
    }

    func transcodeToPCMCAF(from sourceURL: URL, to destinationURL: URL) throws {
        let inputFile = try AVAudioFile(forReading: sourceURL)
        let format = inputFile.processingFormat
        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: format.sampleRate,
            AVNumberOfChannelsKey: Int(format.channelCount),
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]
        let outputFile = try AVAudioFile(
            forWriting: destinationURL,
            settings: settings,
            commonFormat: .pcmFormatFloat32,
            interleaved: false
        )
        let chunkFrames: AVAudioFrameCount = 8_192
        let buffer = try XCTUnwrap(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: chunkFrames))
        while inputFile.framePosition < inputFile.length {
            buffer.frameLength = 0
            try inputFile.read(into: buffer, frameCount: chunkFrames)
            guard buffer.frameLength > 0 else {
                break
            }
            try outputFile.write(from: buffer)
        }
    }

    func readAudioDurationSeconds(at url: URL) throws -> Double {
        let audioFile = try AVAudioFile(forReading: url)
        guard audioFile.fileFormat.sampleRate > 0 else {
            return 0
        }
        return Double(audioFile.length) / audioFile.fileFormat.sampleRate
    }
}
#endif
