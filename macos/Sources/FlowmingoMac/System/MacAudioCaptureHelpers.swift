#if os(macOS)
import AVFoundation
import Foundation

/// Pure PCM buffer conversion and pre-roll ring buffer helpers used by MacAudioCaptureEngine.
enum MacAudioPCMHelper {
    static func convertBuffer(
        _ inputBuffer: AVAudioPCMBuffer,
        converter: AVAudioConverter,
        targetFormat: AVAudioFormat
    ) -> AVAudioPCMBuffer? {
        let ratio = targetFormat.sampleRate / inputBuffer.format.sampleRate
        let capacity = max(1, AVAudioFrameCount(ceil(Double(inputBuffer.frameLength) * ratio)) + 16)
        guard let outputBuffer = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: capacity) else {
            return nil
        }

        var hasProvidedInput = false
        var conversionError: NSError?
        let status = converter.convert(to: outputBuffer, error: &conversionError) { _, outStatus in
            if hasProvidedInput {
                outStatus.pointee = .noDataNow
                return nil
            }
            hasProvidedInput = true
            outStatus.pointee = .haveData
            return inputBuffer
        }

        guard conversionError == nil, status != .error, outputBuffer.frameLength > 0 else {
            return nil
        }
        return outputBuffer
    }

    static func extractMonoSamples(from buffer: AVAudioPCMBuffer) -> [Float] {
        guard let channelData = buffer.floatChannelData else {
            return []
        }
        let count = Int(buffer.frameLength)
        let pointer = UnsafeBufferPointer(start: channelData[0], count: count)
        return Array(pointer)
    }

    static func writeSamples(
        _ samples: [Float],
        format: AVAudioFormat,
        to file: AVAudioFile
    ) -> AVAudioFramePosition {
        guard let buffer = AVAudioPCMBuffer(
            pcmFormat: format,
            frameCapacity: AVAudioFrameCount(samples.count)
        ), let channelData = buffer.floatChannelData else {
            return 0
        }
        buffer.frameLength = AVAudioFrameCount(samples.count)
        samples.withUnsafeBufferPointer { source in
            if let base = source.baseAddress {
                channelData[0].update(from: base, count: samples.count)
            }
        }
        do {
            try file.write(from: buffer)
            return AVAudioFramePosition(buffer.frameLength)
        } catch {
            return 0
        }
    }
}

struct PreRollRingBuffer {
    private var storage: [Float] = []
    private let capacity: Int

    init(capacity: Int) {
        self.capacity = max(1, capacity)
        storage.reserveCapacity(self.capacity)
    }

    mutating func append(_ samples: [Float]) {
        guard !samples.isEmpty else {
            return
        }
        if samples.count >= capacity {
            storage = Array(samples.suffix(capacity))
            return
        }
        storage.append(contentsOf: samples)
        let overflow = storage.count - capacity
        if overflow > 0 {
            storage.removeFirst(overflow)
        }
    }

    mutating func drain() -> [Float] {
        let result = storage
        storage.removeAll(keepingCapacity: true)
        return result
    }

    mutating func clear() {
        storage.removeAll(keepingCapacity: true)
    }
}
#endif
