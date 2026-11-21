#if os(macOS)
import AVFoundation
import FlowmingoCore
import Foundation

enum MacAudioSynthesis {
    static let sampleRate: Double = 16_000

    static func writeSineWaveCAF(
        to url: URL,
        durationSeconds: Double = 2.0,
        frequencyHz: Double = 440.0,
        sampleRate: Double = MacAudioSynthesis.sampleRate,
        channelCount: AVAudioChannelCount = 1
    ) throws -> Int64 {
        let totalFrames = max(1, Int(durationSeconds * sampleRate))
        guard let pcmFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: sampleRate,
            channels: channelCount,
            interleaved: false
        ), let buffer = AVAudioPCMBuffer(
            pcmFormat: pcmFormat,
            frameCapacity: AVAudioFrameCount(totalFrames)
        ), let channelData = buffer.floatChannelData else {
            throw NSError(domain: "MacAudioSynthesis", code: 1, userInfo: [
                NSLocalizedDescriptionKey: "Failed to allocate PCM buffer for CAF synthesis"
            ])
        }

        buffer.frameLength = AVAudioFrameCount(totalFrames)
        let twoPi = 2.0 * Double.pi
        for frame in 0..<totalFrames {
            let time = Double(frame) / sampleRate
            let fadeIn = min(1.0, time / 0.05)
            let fadeOut = min(1.0, max(0.0, (durationSeconds - time) / 0.05))
            let sample = Float(sin(twoPi * frequencyHz * time) * 0.6 * fadeIn * fadeOut)
            for channel in 0..<Int(channelCount) {
                channelData[channel][frame] = sample
            }
        }

        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: sampleRate,
            AVNumberOfChannelsKey: Int(channelCount),
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]

        do {
            let file = try AVAudioFile(
                forWriting: url,
                settings: settings,
                commonFormat: .pcmFormatFloat32,
                interleaved: false
            )
            try file.write(from: buffer)
        }

        return try fileSizeBytes(at: url)
    }

    static func fileSizeBytes(at url: URL) throws -> Int64 {
        let attributes = try FileManager.default.attributesOfItem(atPath: url.path)
        guard let sizeNumber = attributes[.size] as? NSNumber else {
            return 0
        }
        return sizeNumber.int64Value
    }
}

actor FileBackedCAFAudioCapture: AudioCapturing {
    private let sourceCAFURL: URL
    private let durationSeconds: Double
    private let micDeviceName: String
    private var lastWrittenURL: URL?

    init(
        sourceCAFURL: URL,
        durationSeconds: Double,
        micDeviceName: String = "Virtual E2E Microphone"
    ) {
        self.sourceCAFURL = sourceCAFURL
        self.durationSeconds = durationSeconds
        self.micDeviceName = micDeviceName
    }

    func startPreRoll() async {}

    func discardPreRoll() async {}

    func startRecording(to fileURL: URL) async throws -> AudioCaptureStartInfo {
        let fileManager = FileManager.default
        if fileManager.fileExists(atPath: fileURL.path) {
            try fileManager.removeItem(at: fileURL)
        }
        try fileManager.copyItem(at: sourceCAFURL, to: fileURL)
        lastWrittenURL = fileURL
        return AudioCaptureStartInfo(micDeviceName: micDeviceName)
    }

    func stopRecording() async throws -> AudioCaptureStopInfo {
        let size = try lastWrittenURL.map { try MacAudioSynthesis.fileSizeBytes(at: $0) } ?? 0
        lastWrittenURL = nil
        return AudioCaptureStopInfo(durationSeconds: durationSeconds, fileSizeBytes: size)
    }

    func cancelRecording() async throws -> AudioCaptureStopInfo {
        try await stopRecording()
    }
}

actor MacStubHTTPClient: HTTPClient {
    private(set) var capturedRequests: [URLRequest] = []
    private let handler: @Sendable (URLRequest) async throws -> HTTPResponseData

    init(handler: @escaping @Sendable (URLRequest) async throws -> HTTPResponseData) {
        self.handler = handler
    }

    func send(_ request: URLRequest) async throws -> HTTPResponseData {
        capturedRequests.append(request)
        return try await handler(request)
    }
}

struct MacStubFocusDetector: FocusDetecting {
    let focus: FocusContext

    func currentFocus() async -> FocusContext {
        focus
    }
}

actor MacStubTextInserter: TextInserting {
    private(set) var pastedTexts: [String] = []

    func insertText(_ text: String) async throws {
        pastedTexts.append(text)
    }
}

struct MacStubAPIKeyProvider: APIKeyProviding {
    let apiKey: String?

    func currentAPIKey() async -> String? {
        apiKey
    }
}
#endif
