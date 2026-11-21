#if os(macOS)
import AVFoundation
import FlowmingoMacKit
import Foundation
import XCTest

final class MacPreRollAndHelpersE2ETests: XCTestCase {
    private var tempRootURL: URL?

    override func tearDown() {
        if let root = tempRootURL {
            try? FileManager.default.removeItem(at: root)
        }
        tempRootURL = nil
        super.tearDown()
    }

    func testPreRollRingBufferMaintainsChronologicalOrderOnWrapAroundAndDrain() {
        var buffer = PreRollRingBuffer(capacity: 5)
        buffer.append([1.0, 2.0, 3.0])
        buffer.append([4.0, 5.0])
        buffer.append([6.0, 7.0])

        let drained = buffer.drain()
        XCTAssertEqual(drained, [3.0, 4.0, 5.0, 6.0, 7.0])
        XCTAssertTrue(buffer.drain().isEmpty, "Draining should empty the ring buffer")

        // Oversized single append should keep only the newest capacity samples in order.
        buffer.append([10.0, 11.0, 12.0, 13.0, 14.0, 15.0, 16.0])
        XCTAssertEqual(buffer.drain(), [12.0, 13.0, 14.0, 15.0, 16.0])

        buffer.append([20.0, 21.0])
        buffer.clear()
        XCTAssertTrue(buffer.drain().isEmpty)
    }

    func testExtractMonoSamplesAndWriteSamplesOnRealAVAudioPCMBuffer() throws {
        let format = try XCTUnwrap(
            AVAudioFormat(
                commonFormat: .pcmFormatFloat32,
                sampleRate: 16_000,
                channels: 1,
                interleaved: false
            )
        )
        let expected: [Float] = [0.0, 0.25, -0.5, 0.75, -0.25, 0.125]
        let pcmBuffer = try XCTUnwrap(
            AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(expected.count))
        )
        let channelData = try XCTUnwrap(pcmBuffer.floatChannelData)
        pcmBuffer.frameLength = AVAudioFrameCount(expected.count)
        for (index, value) in expected.enumerated() {
            channelData[0][index] = value
        }

        let extracted = MacAudioCaptureHelpers.extractMonoSamples(from: pcmBuffer)
        XCTAssertEqual(extracted, expected)

        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("flowmingo-helper-e2e-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        tempRootURL = root
        let cafURL = root.appendingPathComponent("helper-samples.caf")

        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: 16_000.0,
            AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]
        let writtenFrames: AVAudioFramePosition
        do {
            let outputFile = try AVAudioFile(
                forWriting: cafURL,
                settings: settings,
                commonFormat: .pcmFormatFloat32,
                interleaved: false
            )
            writtenFrames = MacAudioCaptureHelpers.writeSamples(extracted, format: format, to: outputFile)
        }
        XCTAssertEqual(writtenFrames, AVAudioFramePosition(expected.count))

        let readBack = try AVAudioFile(forReading: cafURL)
        XCTAssertEqual(readBack.length, AVAudioFramePosition(expected.count))
    }
}
#endif
