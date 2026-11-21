#if os(macOS)
import AVFoundation
import FlowmingoCore
import FlowmingoMacKit
import Foundation

@main
struct FlowmingoLiveE2ERunner {
    private static let testPhrase = "使用 Swift 開發 Flowmingo，呃，不對，先確認零遺失錄音架構。"

    static func main() async {
        do {
            try await run()
        } catch {
            FileHandle.standardError.write(Data("Live E2E failed: \(error)\n".utf8))
            exit(1)
        }
    }

    private static func run() async throws {
        let env = ProcessInfo.processInfo.environment
        let apiKey = (env["GEMINI_API_KEY"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !apiKey.isEmpty else {
            throw RunnerError.missingAPIKey
        }
        let model = (env["GEMINI_MODEL"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let targetModel = model.isEmpty ? GeminiAudioProvider.defaultModel : model

        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-live-cli-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }

        let sourceCAF = try prepareSourceCAF(in: root, customAudioPath: env["FLOWMINGO_E2E_AUDIO"])
        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("flowmingo-live.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Flowmingo", hints: ["佛羅明哥", "flow mingo"], enabled: true)
        )
        try await vault.upsertDictionaryEntry(
            DictionaryEntry(term: "Swift", hints: ["斯威夫特"], enabled: true)
        )

        let capture = StaticCAFAudioCapture(sourceCAF: sourceCAF)
        let inserter = NoOpTextInserter()
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: GeminiAudioProvider(model: targetModel, httpClient: MacURLSessionHTTPClient()),
                audioCapture: capture,
                audioCompressor: MacAudioCompressor(),
                focusDetector: StaticFocusDetector(),
                textInserter: inserter,
                apiKeyProvider: StaticAPIKeyProvider(apiKey: apiKey)
            )
        )

        print("==> Model: \(targetModel)")
        let started = try await coordinator.startRecording()
        let result = try await coordinator.stopRecordingAndTranscribe()

        guard result.status == .completed else {
            throw RunnerError.transcriptionFailed(
                status: result.status.rawValue,
                kind: result.errorKind?.rawValue ?? "none",
                message: result.errorMessage ?? "unknown error"
            )
        }

        let rawText = (result.rawTranscript ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let polishedText = (result.polishedText ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !rawText.isEmpty, !polishedText.isEmpty else {
            throw RunnerError.emptyOutput
        }

        let m4aURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).m4a")
        let audioFile = try AVAudioFile(forReading: m4aURL)
        guard audioFile.length > 0 else {
            throw RunnerError.corruptedCompressedAudio
        }

        print("==> SUCCESS! Latency: \(result.latencyMs ?? -1) ms")
        print("==> Languages: \(result.detectedLanguages.joined(separator: ", "))")
        print("==> Raw Transcript: \(rawText)")
        print("==> Polished Text:  \(polishedText)")
    }

    private static func prepareSourceCAF(in root: URL, customAudioPath: String?) throws -> URL {
        let targetCAF = root.appendingPathComponent("live-input.caf")
        if let customPath = customAudioPath?.trimmingCharacters(in: .whitespacesAndNewlines),
           !customPath.isEmpty {
            let sourceURL = URL(fileURLWithPath: customPath)
            guard FileManager.default.fileExists(atPath: sourceURL.path) else {
                throw RunnerError.missingAudioFile(customPath)
            }
            if sourceURL.pathExtension.lowercased() == "caf" {
                try FileManager.default.copyItem(at: sourceURL, to: targetCAF)
                return targetCAF
            }
            try transcodeToCAF(from: sourceURL, to: targetCAF)
            return targetCAF
        }

        let voiceCandidates: [(label: String, args: [String])] = [
            ("Meijia", ["-v", "Meijia", "-o", targetCAF.path, "--data-format=LEI16@16000", testPhrase]),
            ("Tingting", ["-v", "Tingting", "-o", targetCAF.path, "--data-format=LEI16@16000", testPhrase]),
            ("default", ["-o", targetCAF.path, "--data-format=LEI16@16000", testPhrase])
        ]

        for candidate in voiceCandidates {
            try? FileManager.default.removeItem(at: targetCAF)
            if runSay(arguments: candidate.args) == 0,
               FileManager.default.fileExists(atPath: targetCAF.path),
               (try? fileSize(at: targetCAF)) ?? 0 > 0 {
                print("==> Synthesized spoken .caf via /usr/bin/say (voice: \(candidate.label))")
                return targetCAF
            }
        }
        throw RunnerError.saySynthesisFailed
    }

    private static func runSay(arguments: [String]) -> Int32 {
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

    private static func transcodeToCAF(from sourceURL: URL, to destinationURL: URL) throws {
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
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 4_096) else {
            throw RunnerError.audioTranscodeFailed
        }
        while inputFile.framePosition < inputFile.length {
            buffer.frameLength = 0
            try inputFile.read(into: buffer, frameCount: 4_096)
            guard buffer.frameLength > 0 else {
                break
            }
            try outputFile.write(from: buffer)
        }
    }

    private static func fileSize(at url: URL) throws -> Int64 {
        let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
        return (attrs[.size] as? NSNumber)?.int64Value ?? 0
    }
}

private enum RunnerError: LocalizedError {
    case missingAPIKey
    case missingAudioFile(String)
    case saySynthesisFailed
    case audioTranscodeFailed
    case transcriptionFailed(status: String, kind: String, message: String)
    case emptyOutput
    case corruptedCompressedAudio

    var errorDescription: String? {
        switch self {
        case .missingAPIKey:
            return "GEMINI_API_KEY environment variable is required."
        case .missingAudioFile(let path):
            return "Audio file not found: \(path)"
        case .saySynthesisFailed:
            return "Failed to synthesize spoken .caf via /usr/bin/say."
        case .audioTranscodeFailed:
            return "Failed to transcode custom audio file to .caf."
        case .transcriptionFailed(let status, let kind, let message):
            return "Transcription did not complete (status=\(status), kind=\(kind)): \(message)"
        case .emptyOutput:
            return "Gemini returned empty rawTranscript or polishedText."
        case .corruptedCompressedAudio:
            return "Compressed .m4a file on disk contains 0 audio frames."
        }
    }
}

private actor StaticCAFAudioCapture: AudioCapturing {
    let sourceCAF: URL
    private var activeURL: URL?

    init(sourceCAF: URL) {
        self.sourceCAF = sourceCAF
    }

    func startPreRoll() async {}
    func discardPreRoll() async {}

    func startRecording(to fileURL: URL) async throws -> AudioCaptureStartInfo {
        activeURL = fileURL
        try FileManager.default.createDirectory(
            at: fileURL.deletingLastPathComponent(),
            withIntermediateDirectories: true
        )
        if FileManager.default.fileExists(atPath: fileURL.path) {
            try FileManager.default.removeItem(at: fileURL)
        }
        try FileManager.default.copyItem(at: sourceCAF, to: fileURL)
        return AudioCaptureStartInfo(micDeviceName: "Live E2E Speech Input")
    }

    func stopRecording() async throws -> AudioCaptureStopInfo {
        guard let url = activeURL else {
            return AudioCaptureStopInfo(durationSeconds: 0, fileSizeBytes: 0)
        }
        activeURL = nil
        let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
        let size = (attrs[.size] as? NSNumber)?.int64Value ?? 0
        let file = try AVAudioFile(forReading: url)
        let duration = Double(file.length) / max(file.fileFormat.sampleRate, 1)
        return AudioCaptureStopInfo(durationSeconds: duration, fileSizeBytes: size)
    }

    func cancelRecording() async throws -> AudioCaptureStopInfo {
        try await stopRecording()
    }
}

private struct StaticFocusDetector: FocusDetecting {
    func currentFocus() async -> FocusContext {
        FocusContext(isTextInputFocused: false, appBundleId: "com.flowmingo.live-e2e")
    }
}

private struct NoOpTextInserter: TextInserting {
    func insertText(_ text: String) async throws {}
}

private struct StaticAPIKeyProvider: APIKeyProviding {
    let apiKey: String
    func currentAPIKey() async -> String? { apiKey }
}
#endif
