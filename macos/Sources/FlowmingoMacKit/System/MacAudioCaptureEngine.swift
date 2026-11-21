#if os(macOS)
import AudioToolbox
import AVFoundation
import CoreAudio
import FlowmingoCore
import Foundation

public struct AudioSamplePacket: Sendable {
    public let samples: [Float]
    public let timestamp: TimeInterval

    public init(samples: [Float], timestamp: TimeInterval) {
        self.samples = samples
        self.timestamp = timestamp
    }
}

public enum AudioCaptureError: Error, LocalizedError, Sendable {
    case invalidAudioFormat
    case failedToCreateConverter
    case failedToOpenAudioFile(String)
    case engineStartFailed(String)

    public var errorDescription: String? {
        switch self {
        case .invalidAudioFormat:
            return "無法建立 16kHz 單聲道音訊格式。"
        case .failedToCreateConverter:
            return "無法建立麥克風取樣率轉換器。"
        case .failedToOpenAudioFile(let detail):
            return "無法建立錄音檔：\(detail)"
        case .engineStartFailed(let detail):
            return "無法啟動麥克風錄音引擎：\(detail)"
        }
    }
}

/// Streams 16kHz Mono PCM directly to a `.caf` file with Pre-roll buffering,
/// live microphone hot-switching, and an ordered AsyncStream for RMS metering.
public final class MacAudioCaptureEngine: AudioCapturing, @unchecked Sendable {
    private static let targetSampleRate: Double = 16_000
    private static let preRollCapacitySamples = 8_000 // 0.5 seconds at 16kHz
    private static let minimumMeterIntervalSeconds: TimeInterval = 0.032 // ~30Hz

    private let stateLock = NSLock()
    private var state = CaptureState()
    private let streamLock = NSLock()
    private var sampleContinuation: AsyncStream<AudioSamplePacket>.Continuation?
    private var lastYieldTimestamp: TimeInterval = 0

    private struct CaptureState {
        var engine: AVAudioEngine?
        var converter: AVAudioConverter?
        var targetFormat: AVAudioFormat?
        var outputFile: AVAudioFile?
        var outputURL: URL?
        var isPreRolling = false
        var isRecording = false
        var totalWrittenFrames: AVAudioFramePosition = 0
        var selectedDeviceUID: String?
        var activeDeviceName: String?
        var preRollBuffer = PreRollRingBuffer(capacity: MacAudioCaptureEngine.preRollCapacitySamples)
    }

    private struct FinalizedCaptureSnapshot {
        let engine: AVAudioEngine?
        let outputURL: URL?
        let totalWrittenFrames: AVAudioFramePosition
    }

    private struct EngineComponents {
        let engine: AVAudioEngine
        let inputFormat: AVAudioFormat
        let converter: AVAudioConverter
    }

    public init(selectedDeviceUID: String? = nil) {
        withStateLock { state in
            state.selectedDeviceUID = selectedDeviceUID
        }
    }

    deinit {
        streamLock.lock()
        let continuation = sampleContinuation
        sampleContinuation = nil
        streamLock.unlock()
        continuation?.finish()
    }

    public func makeSampleStream() -> AsyncStream<AudioSamplePacket> {
        AsyncStream(bufferingPolicy: .bufferingNewest(1)) { continuation in
            streamLock.lock()
            let previous = sampleContinuation
            sampleContinuation = continuation
            lastYieldTimestamp = 0
            streamLock.unlock()
            previous?.finish()
        }
    }

    public func availableMicrophones() -> [AudioInputDevice] {
        MacAudioDeviceCatalog.listInputDevices()
    }

    public func selectMicrophone(uid: String?) {
        withStateLock { state in
            state.selectedDeviceUID = uid
        }
    }

    /// Updates the preferred microphone and, if a recording is currently active,
    /// live-switches the running AVAudioEngine onto the new input device without closing the open CAF file.
    @discardableResult
    public func switchActiveInputDevice(uid: String?) async throws -> String {
        let resolvedDevice = MacAudioDeviceCatalog.resolveDevice(preferredUID: uid)
        let resolvedMicName = resolvedDevice?.name ?? "系統預設麥克風"

        let activeContext: (AVAudioEngine?, AVAudioFormat)? = withStateLock { state in
            state.selectedDeviceUID = uid
            guard state.isRecording, let targetFormat = state.targetFormat else {
                return nil
            }
            let currentEngine = state.engine
            state.engine = nil
            state.converter = nil
            return (currentEngine, targetFormat)
        }

        guard let (oldEngine, targetFormat) = activeContext else {
            return resolvedMicName
        }

        stopEngine(oldEngine)

        let components = try buildEngineComponents(
            device: resolvedDevice,
            targetFormat: targetFormat
        )

        let stillRecording = withStateLock { state -> Bool in
            guard state.isRecording else {
                return false
            }
            state.engine = components.engine
            state.converter = components.converter
            state.activeDeviceName = resolvedMicName
            return true
        }
        guard stillRecording else {
            return resolvedMicName
        }

        try startEngine(
            components.engine,
            inputFormat: components.inputFormat,
            resetRecordingOnFailure: false
        )
        return resolvedMicName
    }

    public func startPreRoll() async {
        let alreadyActive = withStateLock { $0.isRecording || $0.isPreRolling }
        guard !alreadyActive else {
            return
        }
        do {
            _ = try startEnginePipeline(preRollOnly: true, outputURL: nil)
        } catch {
            withStateLock { state in
                state.isPreRolling = false
                state.preRollBuffer.clear()
            }
        }
    }

    public func discardPreRoll() async {
        let engineToStop: AVAudioEngine? = withStateLock { state in
            guard !state.isRecording else {
                return nil
            }
            state.isPreRolling = false
            state.preRollBuffer.clear()
            let engine = state.engine
            state.engine = nil
            state.converter = nil
            return engine
        }
        stopEngine(engineToStop)
    }

    public func startRecording(to fileURL: URL) async throws -> AudioCaptureStartInfo {
        let micName = try startEnginePipeline(preRollOnly: false, outputURL: fileURL)
        return AudioCaptureStartInfo(micDeviceName: micName)
    }

    public func stopRecording() async throws -> AudioCaptureStopInfo {
        finalizeCaptureSession()
    }

    public func cancelRecording() async throws -> AudioCaptureStopInfo {
        finalizeCaptureSession()
    }

    private func withStateLock<T>(_ body: (inout CaptureState) -> T) -> T {
        stateLock.lock()
        defer { stateLock.unlock() }
        return body(&state)
    }

    private func startEnginePipeline(preRollOnly: Bool, outputURL: URL?) throws -> String? {
        guard let targetFormat = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.targetSampleRate,
            channels: 1,
            interleaved: false
        ) else {
            throw AudioCaptureError.invalidAudioFormat
        }

        let openedFile = try outputURL.map { try createCAFFile(at: $0) }
        if !preRollOnly, let file = openedFile, let outputURL,
           let reusedMic = tryReusePreRollEngine(
               outputFile: file,
               outputURL: outputURL,
               targetFormat: targetFormat
           ) {
            return reusedMic
        }

        return try launchFreshEngine(
            preRollOnly: preRollOnly,
            outputFile: openedFile,
            outputURL: outputURL,
            targetFormat: targetFormat
        )
    }

    private func tryReusePreRollEngine(
        outputFile: AVAudioFile,
        outputURL: URL,
        targetFormat: AVAudioFormat
    ) -> String? {
        withStateLock { state -> String? in
            guard state.isPreRolling, state.engine != nil else {
                return nil
            }
            let preRollSamples = state.preRollBuffer.drain()
            if !preRollSamples.isEmpty {
                let written = MacAudioPCMHelper.writeSamples(preRollSamples, format: targetFormat, to: outputFile)
                state.totalWrittenFrames += written
            }
            state.outputFile = outputFile
            state.outputURL = outputURL
            state.isPreRolling = false
            state.isRecording = true
            return state.activeDeviceName ?? "系統預設麥克風"
        }
    }

    private func launchFreshEngine(
        preRollOnly: Bool,
        outputFile: AVAudioFile?,
        outputURL: URL?,
        targetFormat: AVAudioFormat
    ) throws -> String? {
        let preferredUID = withStateLock { $0.selectedDeviceUID }
        let resolvedDevice = MacAudioDeviceCatalog.resolveDevice(preferredUID: preferredUID)
        let components = try buildEngineComponents(
            device: resolvedDevice,
            targetFormat: targetFormat
        )

        let resolvedMicName = resolvedDevice?.name ?? "系統預設麥克風"
        withStateLock { state in
            state.engine = components.engine
            state.converter = components.converter
            state.targetFormat = targetFormat
            state.outputFile = outputFile
            state.outputURL = outputURL
            state.isPreRolling = preRollOnly
            state.isRecording = !preRollOnly
            state.totalWrittenFrames = 0
            state.activeDeviceName = resolvedMicName
            if preRollOnly {
                state.preRollBuffer.clear()
            }
        }

        try startEngine(
            components.engine,
            inputFormat: components.inputFormat,
            resetRecordingOnFailure: true
        )
        return resolvedMicName
    }

    private func buildEngineComponents(
        device: AudioInputDevice?,
        targetFormat: AVAudioFormat
    ) throws -> EngineComponents {
        let engine = AVAudioEngine()
        configureInputDevice(engine: engine, device: device)
        let inputFormat = engine.inputNode.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0, inputFormat.channelCount > 0 else {
            throw AudioCaptureError.invalidAudioFormat
        }
        guard let converter = AVAudioConverter(from: inputFormat, to: targetFormat) else {
            throw AudioCaptureError.failedToCreateConverter
        }
        return EngineComponents(engine: engine, inputFormat: inputFormat, converter: converter)
    }

    private func startEngine(
        _ engine: AVAudioEngine,
        inputFormat: AVAudioFormat,
        resetRecordingOnFailure: Bool
    ) throws {
        engine.inputNode.installTap(onBus: 0, bufferSize: 1024, format: inputFormat) { [weak self] buffer, _ in
            self?.processIncomingBuffer(buffer)
        }
        engine.prepare()
        do {
            try engine.start()
        } catch {
            stopEngine(engine)
            withStateLock { state in
                state.engine = nil
                state.converter = nil
                if resetRecordingOnFailure {
                    state.outputFile = nil
                    state.isPreRolling = false
                    state.isRecording = false
                }
            }
            throw AudioCaptureError.engineStartFailed(error.localizedDescription)
        }
    }
}

private extension MacAudioCaptureEngine {
    func createCAFFile(at url: URL) throws -> AVAudioFile {
        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: Self.targetSampleRate,
            AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false,
            AVLinearPCMIsNonInterleaved: false
        ]
        do {
            return try AVAudioFile(
                forWriting: url,
                settings: settings,
                commonFormat: .pcmFormatFloat32,
                interleaved: false
            )
        } catch {
            throw AudioCaptureError.failedToOpenAudioFile(error.localizedDescription)
        }
    }

    func configureInputDevice(engine: AVAudioEngine, device: AudioInputDevice?) {
        guard let device, let audioUnit = engine.inputNode.audioUnit else {
            return
        }
        var deviceID = device.deviceID
        _ = AudioUnitSetProperty(
            audioUnit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &deviceID,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )
    }

    func processIncomingBuffer(_ inputBuffer: AVAudioPCMBuffer) {
        let timestamp = ProcessInfo.processInfo.systemUptime
        let samplesToEmit: [Float]? = withStateLock { state -> [Float]? in
            guard let converter = state.converter, let targetFormat = state.targetFormat else {
                return nil
            }
            guard let converted = MacAudioPCMHelper.convertBuffer(
                inputBuffer,
                converter: converter,
                targetFormat: targetFormat
            ) else {
                return nil
            }

            let samples = MacAudioPCMHelper.extractMonoSamples(from: converted)
            guard !samples.isEmpty else {
                return nil
            }

            if state.isRecording, let file = state.outputFile {
                do {
                    try file.write(from: converted)
                    state.totalWrittenFrames += AVAudioFramePosition(converted.frameLength)
                } catch {
                    return samples
                }
                return samples
            } else if state.isPreRolling {
                state.preRollBuffer.append(samples)
            }
            return nil
        }

        if let samplesToEmit {
            emitSamplePacket(samples: samplesToEmit, timestamp: timestamp)
        }
    }

    func emitSamplePacket(samples: [Float], timestamp: TimeInterval) {
        streamLock.lock()
        let shouldYield = (timestamp - lastYieldTimestamp) >= Self.minimumMeterIntervalSeconds
            || SilentMicWatchdog.computeRMSDBFS(samples: samples) >= -55.0
        let continuation = shouldYield ? sampleContinuation : nil
        if shouldYield {
            lastYieldTimestamp = timestamp
        }
        streamLock.unlock()

        continuation?.yield(AudioSamplePacket(samples: samples, timestamp: timestamp))
    }

    func finalizeCaptureSession() -> AudioCaptureStopInfo {
        let snapshot = withStateLock { state -> FinalizedCaptureSnapshot in
            let current = FinalizedCaptureSnapshot(
                engine: state.engine,
                outputURL: state.outputURL,
                totalWrittenFrames: state.totalWrittenFrames
            )
            state.outputFile = nil
            state.engine = nil
            state.converter = nil
            state.outputURL = nil
            state.isPreRolling = false
            state.isRecording = false
            state.totalWrittenFrames = 0
            state.preRollBuffer.clear()
            return current
        }

        stopEngine(snapshot.engine)

        // W11: A 0-frame recording only contains a ~4KB CAF header and no real audio.
        guard snapshot.totalWrittenFrames > 0 else {
            if let url = snapshot.outputURL {
                try? FileManager.default.removeItem(at: url)
            }
            return AudioCaptureStopInfo(durationSeconds: 0, fileSizeBytes: 0)
        }

        let duration = Double(snapshot.totalWrittenFrames) / Self.targetSampleRate
        var fileSize: Int64 = 0
        if let url = snapshot.outputURL,
           let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
           let sizeNumber = attrs[.size] as? NSNumber {
            fileSize = sizeNumber.int64Value
        }

        return AudioCaptureStopInfo(durationSeconds: duration, fileSizeBytes: fileSize)
    }

    func stopEngine(_ engine: AVAudioEngine?) {
        guard let engine else {
            return
        }
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
    }
}
#endif
