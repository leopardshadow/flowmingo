import Foundation

public struct AudioMeterSnapshot: Sendable, Equatable {
    public let rmsDBFS: Float
    public let normalizedLevel: Float
    public let isSilentWarningActive: Bool
    public let continuousSilenceDuration: TimeInterval

    public init(
        rmsDBFS: Float,
        normalizedLevel: Float,
        isSilentWarningActive: Bool,
        continuousSilenceDuration: TimeInterval
    ) {
        self.rmsDBFS = rmsDBFS
        self.normalizedLevel = normalizedLevel
        self.isSilentWarningActive = isSilentWarningActive
        self.continuousSilenceDuration = continuousSilenceDuration
    }
}

/// Monitors real-time microphone RMS levels and raises a warning after continuous silence.
public struct SilentMicWatchdog: Sendable {
    public static let floorDBFS: Float = -160.0

    public let silenceThresholdDBFS: Float
    public let warningDurationSeconds: TimeInterval
    public private(set) var isWarningActive = false
    public private(set) var continuousSilenceDuration: TimeInterval = 0

    private var silenceStartTimestamp: TimeInterval?

    public init(silenceThresholdDBFS: Float = -55.0, warningDurationSeconds: TimeInterval = 3.0) {
        self.silenceThresholdDBFS = silenceThresholdDBFS
        self.warningDurationSeconds = warningDurationSeconds
    }

    public static func computeRMSDBFS(samples: [Float]) -> Float {
        guard !samples.isEmpty else {
            return floorDBFS
        }
        var sumOfSquares: Double = 0
        for sample in samples {
            let value = Double(sample)
            sumOfSquares += value * value
        }
        let rms = sqrt(sumOfSquares / Double(samples.count))
        guard rms > 1e-8 else {
            return floorDBFS
        }
        let dbfs = Float(20.0 * log10(rms))
        return min(0.0, max(floorDBFS, dbfs))
    }

    public static func normalizeLevel(dbfs: Float, minDBFS: Float = -60.0, maxDBFS: Float = 0.0) -> Float {
        guard maxDBFS > minDBFS else {
            return 0.0
        }
        let ratio = (dbfs - minDBFS) / (maxDBFS - minDBFS)
        return min(1.0, max(0.0, ratio))
    }

    public mutating func reset() {
        isWarningActive = false
        continuousSilenceDuration = 0
        silenceStartTimestamp = nil
    }

    public mutating func ingest(samples: [Float], timestamp: TimeInterval) -> AudioMeterSnapshot {
        let rmsDBFS = Self.computeRMSDBFS(samples: samples)
        return ingest(rmsDBFS: rmsDBFS, timestamp: timestamp)
    }

    public mutating func ingest(rmsDBFS: Float, timestamp: TimeInterval) -> AudioMeterSnapshot {
        if rmsDBFS < silenceThresholdDBFS {
            if let start = silenceStartTimestamp {
                continuousSilenceDuration = max(0, timestamp - start)
            } else {
                silenceStartTimestamp = timestamp
                continuousSilenceDuration = 0
            }
            if continuousSilenceDuration >= warningDurationSeconds {
                isWarningActive = true
            }
        } else {
            silenceStartTimestamp = nil
            continuousSilenceDuration = 0
            isWarningActive = false
        }

        return AudioMeterSnapshot(
            rmsDBFS: rmsDBFS,
            normalizedLevel: Self.normalizeLevel(dbfs: rmsDBFS),
            isSilentWarningActive: isWarningActive,
            continuousSilenceDuration: continuousSilenceDuration
        )
    }
}
