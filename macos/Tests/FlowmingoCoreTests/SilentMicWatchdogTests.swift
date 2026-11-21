import FlowmingoCore
import XCTest

final class SilentMicWatchdogTests: XCTestCase {
    func testComputeRMSDBFSForSilenceAndLoudSignal() {
        let silentDBFS = SilentMicWatchdog.computeRMSDBFS(samples: [0.0, 0.0, 0.0, 0.0])
        XCTAssertLessThan(silentDBFS, -55.0)

        let emptyDBFS = SilentMicWatchdog.computeRMSDBFS(samples: [])
        XCTAssertLessThan(emptyDBFS, -55.0)

        let fullScaleDBFS = SilentMicWatchdog.computeRMSDBFS(samples: [1.0, -1.0, 1.0, -1.0])
        XCTAssertEqual(fullScaleDBFS, 0.0, accuracy: 0.01)

        let halfScaleDBFS = SilentMicWatchdog.computeRMSDBFS(samples: [0.5, -0.5, 0.5, -0.5])
        XCTAssertEqual(halfScaleDBFS, -6.02, accuracy: 0.1)
    }

    func testNormalizeLevelClampsToZeroThroughOne() {
        XCTAssertEqual(SilentMicWatchdog.normalizeLevel(dbfs: -90.0), 0.0, accuracy: 0.001)
        XCTAssertEqual(SilentMicWatchdog.normalizeLevel(dbfs: -60.0), 0.0, accuracy: 0.001)
        XCTAssertEqual(SilentMicWatchdog.normalizeLevel(dbfs: -30.0), 0.5, accuracy: 0.001)
        XCTAssertEqual(SilentMicWatchdog.normalizeLevel(dbfs: 0.0), 1.0, accuracy: 0.001)
        XCTAssertEqual(SilentMicWatchdog.normalizeLevel(dbfs: 5.0), 1.0, accuracy: 0.001)
    }

    func testSilenceUnderThreeSecondsDoesNotWarn() {
        var watchdog = SilentMicWatchdog(silenceThresholdDBFS: -55.0, warningDurationSeconds: 3.0)

        let first = watchdog.ingest(rmsDBFS: -70.0, timestamp: 100.0)
        XCTAssertFalse(first.isSilentWarningActive)
        XCTAssertEqual(first.continuousSilenceDuration, 0.0, accuracy: 0.001)

        let middle = watchdog.ingest(rmsDBFS: -65.0, timestamp: 102.9)
        XCTAssertFalse(middle.isSilentWarningActive)
        XCTAssertEqual(middle.continuousSilenceDuration, 2.9, accuracy: 0.01)
    }

    func testContinuousSilenceAtOrOverThreeSecondsTriggersWarning() {
        var watchdog = SilentMicWatchdog(silenceThresholdDBFS: -55.0, warningDurationSeconds: 3.0)

        _ = watchdog.ingest(rmsDBFS: -72.0, timestamp: 10.0)
        _ = watchdog.ingest(rmsDBFS: -60.0, timestamp: 11.5)
        let triggered = watchdog.ingest(rmsDBFS: -58.0, timestamp: 13.0)

        XCTAssertTrue(triggered.isSilentWarningActive)
        XCTAssertEqual(triggered.continuousSilenceDuration, 3.0, accuracy: 0.01)
        XCTAssertTrue(watchdog.isWarningActive)
    }

    func testValidSpeechClearsActiveWarningAndResetsSilenceTimer() {
        var watchdog = SilentMicWatchdog(silenceThresholdDBFS: -55.0, warningDurationSeconds: 3.0)

        _ = watchdog.ingest(samples: [0.0, 0.0, 0.0], timestamp: 0.0)
        let warned = watchdog.ingest(samples: [0.0, 0.0, 0.0], timestamp: 3.2)
        XCTAssertTrue(warned.isSilentWarningActive)

        let speech = watchdog.ingest(samples: [0.2, -0.25, 0.18, -0.22], timestamp: 3.4)
        XCTAssertFalse(speech.isSilentWarningActive)
        XCTAssertEqual(speech.continuousSilenceDuration, 0.0, accuracy: 0.001)
        XCTAssertGreaterThan(speech.normalizedLevel, 0.5)

        let newSilence = watchdog.ingest(samples: [0.0, 0.0], timestamp: 5.0)
        XCTAssertFalse(newSilence.isSilentWarningActive)
    }
}
