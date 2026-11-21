#if os(macOS)
import AVFoundation
import FlowmingoCore
import FlowmingoMacKit
import Foundation
import XCTest

final class MacAudioCompressionE2ETests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    private func makeTempDirectory() throws -> URL {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-mac-e2e-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        tempRootURL = root
        return root
    }

    func testCompressRealSynthesizedCAFToM4AVerifiesFormatDurationAndSizeReduction() async throws {
        let root = try makeTempDirectory()
        let cafURL = root.appendingPathComponent("tone-2s.caf")
        let m4aURL = root.appendingPathComponent("tone-2s.m4a")

        let cafSize = try MacAudioSynthesis.writeSineWaveCAF(
            to: cafURL,
            durationSeconds: 2.0,
            frequencyHz: 440.0
        )
        XCTAssertGreaterThan(cafSize, 60_000, "2.0s 16kHz 16-bit PCM CAF should be > 60KB")

        let compressor = MacAudioCompressor()
        try await compressor.compressToM4A(sourceURL: cafURL, destinationURL: m4aURL)

        let m4aSize = try MacAudioSynthesis.fileSizeBytes(at: m4aURL)
        XCTAssertGreaterThan(m4aSize, 0)
        XCTAssertLessThan(m4aSize, cafSize, "Compressed AAC .m4a should be smaller than raw PCM .caf")

        let outputFile = try AVAudioFile(forReading: m4aURL)
        XCTAssertGreaterThan(outputFile.length, 0)
        XCTAssertEqual(outputFile.fileFormat.sampleRate, 16_000, accuracy: 1.0)
        XCTAssertEqual(outputFile.fileFormat.channelCount, 1)

        let duration = Double(outputFile.length) / outputFile.fileFormat.sampleRate
        XCTAssertEqual(duration, 2.0, accuracy: 0.35)

        let readCapacity: AVAudioFrameCount = 2_048
        let readBuffer = try XCTUnwrap(
            AVAudioPCMBuffer(pcmFormat: outputFile.processingFormat, frameCapacity: readCapacity)
        )
        try outputFile.read(into: readBuffer, frameCount: readCapacity)
        XCTAssertGreaterThan(readBuffer.frameLength, 0)
    }

    func testCompress48kHzStereoCAFResamplesTo16kHzMonoM4A() async throws {
        let root = try makeTempDirectory()
        let cafURL = root.appendingPathComponent("stereo-48k.caf")
        let m4aURL = root.appendingPathComponent("mono-16k.m4a")

        let cafSize = try MacAudioSynthesis.writeSineWaveCAF(
            to: cafURL,
            durationSeconds: 1.5,
            frequencyHz: 523.25,
            sampleRate: 48_000,
            channelCount: 2
        )
        XCTAssertGreaterThan(cafSize, 250_000)

        let compressor = MacAudioCompressor()
        try await compressor.compressToM4A(sourceURL: cafURL, destinationURL: m4aURL)

        let m4aSize = try MacAudioSynthesis.fileSizeBytes(at: m4aURL)
        XCTAssertGreaterThan(m4aSize, 0)
        XCTAssertLessThan(m4aSize, cafSize)

        let outputFile = try AVAudioFile(forReading: m4aURL)
        XCTAssertGreaterThan(outputFile.length, 0)
        XCTAssertEqual(outputFile.fileFormat.sampleRate, 16_000, accuracy: 1.0)
        XCTAssertEqual(outputFile.fileFormat.channelCount, 1)
        let duration = Double(outputFile.length) / outputFile.fileFormat.sampleRate
        XCTAssertEqual(duration, 1.5, accuracy: 0.35)
    }

    func testFullCoordinatorE2EWithRealMacAudioCompressorAndAudioFileSwap() async throws {
        let root = try makeTempDirectory()
        let sourceCAF = root.appendingPathComponent("source.caf")
        let cafSize = try MacAudioSynthesis.writeSineWaveCAF(to: sourceCAF, durationSeconds: 2.0)

        let recordingsDir = root.appendingPathComponent("recordings", isDirectory: true)
        let vault = try SQLiteRecordingVault(
            databaseURL: root.appendingPathComponent("flowmingo.sqlite"),
            recordingsDirectoryURL: recordingsDir
        )
        let httpClient = MacStubHTTPClient { _ in
            try Self.makeGeminiSuccessResponse()
        }
        let inserter = MacStubTextInserter()
        let coordinator = DictationCoordinator(
            dependencies: DictationCoordinatorDependencies(
                vault: vault,
                provider: GeminiAudioProvider(model: "gemini-2.5-flash", httpClient: httpClient),
                audioCapture: FileBackedCAFAudioCapture(sourceCAFURL: sourceCAF, durationSeconds: 2.0),
                audioCompressor: MacAudioCompressor(),
                focusDetector: MacStubFocusDetector(
                    focus: FocusContext(isTextInputFocused: true, appBundleId: "com.apple.Notes")
                ),
                textInserter: inserter,
                apiKeyProvider: MacStubAPIKeyProvider(apiKey: "mac-e2e-test-key")
            )
        )

        let started = try await coordinator.startRecording()
        let completed = try await coordinator.stopRecordingAndTranscribe()

        XCTAssertEqual(completed.status, .completed)
        XCTAssertEqual(completed.audioFormat, .m4a)
        XCTAssertEqual(completed.polishedText, "實機壓縮測試成功。")

        let requests = await httpClient.capturedRequests
        XCTAssertEqual(requests.count, 1)
        let sentAACBytes = try extractUploadedAudioBytes(from: requests[0])
        XCTAssertGreaterThan(sentAACBytes.count, 0)
        XCTAssertLessThan(Int64(sentAACBytes.count), cafSize)

        let m4aURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).m4a")
        let cafURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).caf")
        let tmpURL = recordingsDir.appendingPathComponent("\(started.id.uuidString).tmp.m4a")
        XCTAssertTrue(FileManager.default.fileExists(atPath: m4aURL.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: cafURL.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: tmpURL.path))

        let swappedFile = try AVAudioFile(forReading: m4aURL)
        XCTAssertGreaterThan(swappedFile.length, 0)
        XCTAssertEqual(swappedFile.fileFormat.sampleRate, 16_000, accuracy: 1.0)
        XCTAssertEqual(swappedFile.fileFormat.channelCount, 1)

        let pasted = await inserter.pastedTexts
        XCTAssertEqual(pasted, ["實機壓縮測試成功。"])
    }
}

private extension MacAudioCompressionE2ETests {
    static func makeGeminiSuccessResponse() throws -> HTTPResponseData {
        let innerJSON = """
        {
          "raw_transcript": "實機壓縮測試成功",
          "polished_text": "實機壓縮測試成功。",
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
        return HTTPResponseData(statusCode: 200, data: try JSONSerialization.data(withJSONObject: envelope))
    }

    func extractUploadedAudioBytes(from request: URLRequest) throws -> Data {
        let bodyData = try XCTUnwrap(request.httpBody)
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: bodyData) as? [String: Any])
        let contents = try XCTUnwrap(json["contents"] as? [[String: Any]])
        let parts = try XCTUnwrap(contents.first?["parts"] as? [[String: Any]])
        let inlinePart = try XCTUnwrap(parts.first(where: { $0["inlineData"] != nil }))
        let inlineData = try XCTUnwrap(inlinePart["inlineData"] as? [String: Any])
        XCTAssertEqual(inlineData["mimeType"] as? String, "audio/mp4")
        let base64 = try XCTUnwrap(inlineData["data"] as? String)
        return try XCTUnwrap(Data(base64Encoded: base64))
    }
}
#endif
