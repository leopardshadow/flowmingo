#if os(macOS)
import AVFoundation
import FlowmingoCore
import Foundation

public enum AudioCompressionError: Error, LocalizedError, Sendable {
    case invalidProcessingFormat
    case outputVerificationFailed
    case compressionFailed(String)

    public var errorDescription: String? {
        switch self {
        case .invalidProcessingFormat:
            return "無法建立音檔轉存格式。"
        case .outputVerificationFailed:
            return "轉存後的 M4A 音檔無效或為空，已保留原 CAF 音檔。"
        case .compressionFailed(let detail):
            return "音檔壓縮失敗：\(detail)"
        }
    }
}

/// Safely compresses PCM `.caf` recordings into lightweight 16kHz Mono AAC `.m4a` files
/// and verifies non-empty output before returning.
public struct MacAudioCompressor: AudioCompressing, Sendable {
    private static let outputSampleRate: Double = 16_000
    private static let outputBitRate = 32_000
    private static let chunkFrameCapacity: AVAudioFrameCount = 8_192

    public init() {}

    public func compressToM4A(sourceURL: URL, destinationURL: URL) async throws {
        try await Task.detached(priority: .utility) {
            try Self.performCompression(sourceURL: sourceURL, destinationURL: destinationURL)
        }.value
    }

    private static func performCompression(sourceURL: URL, destinationURL: URL) throws {
        let fileManager = FileManager.default
        if fileManager.fileExists(atPath: destinationURL.path) {
            try? fileManager.removeItem(at: destinationURL)
        }

        do {
            try encodeAAC(sourceURL: sourceURL, destinationURL: destinationURL)
        } catch {
            try? fileManager.removeItem(at: destinationURL)
            throw AudioCompressionError.compressionFailed(error.localizedDescription)
        }

        guard fileManager.fileExists(atPath: destinationURL.path),
              let attributes = try? fileManager.attributesOfItem(atPath: destinationURL.path),
              let sizeNumber = attributes[.size] as? NSNumber,
              sizeNumber.int64Value > 0 else {
            try? fileManager.removeItem(at: destinationURL)
            throw AudioCompressionError.outputVerificationFailed
        }
    }

    private static func encodeAAC(sourceURL: URL, destinationURL: URL) throws {
        let inputFile = try AVAudioFile(forReading: sourceURL)
        let sourceFormat = inputFile.processingFormat
        guard let targetPCMFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: outputSampleRate,
            channels: 1,
            interleaved: false
        ) else {
            throw AudioCompressionError.invalidProcessingFormat
        }

        let needsConversion = sourceFormat.sampleRate != targetPCMFormat.sampleRate
            || sourceFormat.channelCount != targetPCMFormat.channelCount
        let converter: AVAudioConverter?
        if needsConversion {
            guard let created = AVAudioConverter(from: sourceFormat, to: targetPCMFormat) else {
                throw AudioCompressionError.invalidProcessingFormat
            }
            converter = created
        } else {
            converter = nil
        }

        let aacSettings: [String: Any] = [
            AVFormatIDKey: kAudioFormatMPEG4AAC,
            AVSampleRateKey: outputSampleRate,
            AVNumberOfChannelsKey: 1,
            AVEncoderBitRateKey: outputBitRate
        ]

        let outputFile = try AVAudioFile(
            forWriting: destinationURL,
            settings: aacSettings,
            commonFormat: .pcmFormatFloat32,
            interleaved: false
        )

        guard let readBuffer = AVAudioPCMBuffer(
            pcmFormat: sourceFormat,
            frameCapacity: chunkFrameCapacity
        ) else {
            throw AudioCompressionError.invalidProcessingFormat
        }

        while inputFile.framePosition < inputFile.length {
            readBuffer.frameLength = 0
            try inputFile.read(into: readBuffer, frameCount: chunkFrameCapacity)
            guard readBuffer.frameLength > 0 else {
                break
            }

            if let converter {
                let converted = try convertChunk(
                    readBuffer,
                    converter: converter,
                    sourceFormat: sourceFormat,
                    targetFormat: targetPCMFormat
                )
                if converted.frameLength > 0 {
                    try outputFile.write(from: converted)
                }
            } else {
                try outputFile.write(from: readBuffer)
            }
        }
    }

    private static func convertChunk(
        _ inputBuffer: AVAudioPCMBuffer,
        converter: AVAudioConverter,
        sourceFormat: AVAudioFormat,
        targetFormat: AVAudioFormat
    ) throws -> AVAudioPCMBuffer {
        let ratio = targetFormat.sampleRate / sourceFormat.sampleRate
        let outCapacity = max(1, AVAudioFrameCount(ceil(Double(inputBuffer.frameLength) * ratio)) + 16)
        guard let converted = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: outCapacity) else {
            throw AudioCompressionError.invalidProcessingFormat
        }
        var supplied = false
        var convertError: NSError?
        _ = converter.convert(to: converted, error: &convertError) { _, outStatus in
            if supplied {
                outStatus.pointee = .noDataNow
                return nil
            }
            supplied = true
            outStatus.pointee = .haveData
            return inputBuffer
        }
        if let convertError {
            throw convertError
        }
        return converted
    }
}
#endif
