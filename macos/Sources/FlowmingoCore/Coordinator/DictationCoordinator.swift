import Foundation

/// Orchestrates Zero-Audio-Loss recording, transcription, retry recovery, and smart output delivery.
public actor DictationCoordinator {
    public private(set) var hudState: HUDState = .idle
    public private(set) var deliveryEvents: [DeliveryEvent] = []
    public private(set) var activeRecordId: UUID?
    public private(set) var connectivity: NetworkConnectivity = .online

    let dependencies: DictationCoordinatorDependencies
    var activeTranscriptionTasks: [UUID: Task<RecordingRecord, Error>] = [:]
    var cancelledTranscriptionIDs: Set<UUID> = []
    private var hotkeyMachine = HotkeyStateMachine()
    private var silentWatchdog = SilentMicWatchdog()
    private var activeMicDeviceName: String?
    private var onHUDStateChange: (@Sendable (HUDState) async -> Void)?
    private var onDeliveryEvent: (@Sendable (DeliveryEvent) async -> Void)?

    public init(
        dependencies: DictationCoordinatorDependencies,
        onHUDStateChange: (@Sendable (HUDState) async -> Void)? = nil,
        onDeliveryEvent: (@Sendable (DeliveryEvent) async -> Void)? = nil
    ) {
        self.dependencies = dependencies
        self.onHUDStateChange = onHUDStateChange
        self.onDeliveryEvent = onDeliveryEvent
    }

    public func bootstrap() async throws -> CrashRecoveryReport {
        try await dependencies.vault.performCrashRecovery(now: dependencies.clock.now())
    }

    public func handleHotkey(_ event: HotkeyEvent) async throws {
        let action = hotkeyMachine.handle(event)
        switch action {
        case .none:
            return
        case .startPreRoll:
            await dependencies.audioCapture.startPreRoll()
        case .discardPreRoll:
            await dependencies.audioCapture.discardPreRoll()
        case .startRecording:
            _ = try await startRecording()
        case .stopRecording:
            _ = try await stopRecordingAndTranscribe()
        case .cancelRecording:
            try await cancelRecording()
        }
    }

    public func ingestAudioLevel(samples: [Float], timestamp: TimeInterval) async -> AudioMeterSnapshot {
        let snapshot = silentWatchdog.ingest(samples: samples, timestamp: timestamp)
        if let activeRecordId, case .recording = hudState {
            let nextHUD = HUDState.recording(
                recordId: activeRecordId,
                micDeviceName: activeMicDeviceName,
                silentWarning: snapshot.isSilentWarningActive
            )
            if nextHUD != hudState {
                await updateHUD(nextHUD)
            }
        }
        return snapshot
    }

    public func resetSilentWatchdog(micDeviceName: String) async {
        silentWatchdog.reset()
        activeMicDeviceName = micDeviceName
        if let activeRecordId, case .recording = hudState {
            await updateHUD(
                .recording(
                    recordId: activeRecordId,
                    micDeviceName: micDeviceName,
                    silentWarning: false
                )
            )
        }
    }

    public func startRecording() async throws -> RecordingRecord {
        let now = dependencies.clock.now()
        let recordId = UUID()
        let relativePath = "\(recordId.uuidString).caf"
        let audioURL = await dependencies.vault.audioFileURL(for: relativePath)
        let focusContext = await dependencies.focusDetector.currentFocus()

        var record = RecordingRecord(
            id: recordId,
            createdAt: now,
            updatedAt: now,
            status: .recording,
            audioRelativePath: relativePath,
            audioFormat: .caf,
            targetAppBundleId: focusContext.appBundleId
        )

        // Zero Audio Loss Invariant 1: Write-ahead DB row before/as audio streams to disk.
        try await dependencies.vault.insertRecording(record)

        let startInfo: AudioCaptureStartInfo
        do {
            startInfo = try await dependencies.audioCapture.startRecording(to: audioURL)
        } catch {
            try? await dependencies.vault.deleteRecording(id: recordId, mode: .deleteRecordAndAudio)
            clearActiveRecordingContext()
            await updateHUD(.idle)
            throw error
        }

        record.micDeviceName = startInfo.micDeviceName
        record.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(record)

        activeRecordId = recordId
        activeMicDeviceName = startInfo.micDeviceName
        silentWatchdog.reset()
        hotkeyMachine.setMode(.recording)

        await updateHUD(.recording(recordId: recordId, micDeviceName: startInfo.micDeviceName, silentWarning: false))
        return record
    }

    public func stopRecordingAndTranscribe() async throws -> RecordingRecord {
        guard let recordId = activeRecordId,
              var record = try await dependencies.vault.fetchRecording(id: recordId) else {
            throw VaultError.recordNotFound(activeRecordId ?? UUID())
        }

        let stopFocus = await dependencies.focusDetector.currentFocus()
        let stopInfo = try await dependencies.audioCapture.stopRecording()
        clearActiveRecordingContext()

        let actualSize = await validatedAudioSizeBytes(for: record, reportedSize: stopInfo.fileSizeBytes)
        let now = dependencies.clock.now()
        record.durationSeconds = stopInfo.durationSeconds
        record.audioSizeBytes = actualSize
        record.targetAppBundleId = stopFocus.appBundleId
        record.updatedAt = now

        // Zero Audio Loss Invariant 2: Verify file exists and >0 bytes before advancing to recordedPending.
        guard actualSize > 0 else {
            record.status = .failedActionRequired
            record.errorKind = .audioCorrupted
            record.errorMessage = "Recorded audio file is missing or 0 bytes"
            try await dependencies.vault.updateRecording(record)
            await updateHUD(.actionRequired(
                recordId: record.id,
                errorKind: .audioCorrupted,
                errorMessage: record.errorMessage ?? TranscriptionErrorKind.audioCorrupted.userFacingSummary
            ))
            await emit(.transcriptionActionRequired(record: record, errorKind: .audioCorrupted))
            return record
        }

        record.status = .recordedPending
        try await dependencies.vault.updateRecording(record)

        return try await transcribeRecord(
            id: record.id,
            isDelayedRetry: false,
            originalFocusAppBundleId: stopFocus.appBundleId
        )
    }

    public func cancelRecording() async throws {
        guard let recordId = activeRecordId,
              var record = try await dependencies.vault.fetchRecording(id: recordId) else {
            clearActiveRecordingContext()
            await updateHUD(.idle)
            return
        }

        let stopInfo = try await dependencies.audioCapture.cancelRecording()
        clearActiveRecordingContext()

        if stopInfo.durationSeconds < dependencies.cancelSaveThresholdSeconds {
            try await dependencies.vault.deleteRecording(id: recordId, mode: .deleteRecordAndAudio)
            await updateHUD(.idle)
            await emit(.cancelledDiscarded)
        } else {
            let actualSize = await validatedAudioSizeBytes(for: record, reportedSize: stopInfo.fileSizeBytes)
            record.status = .cancelledSaved
            record.durationSeconds = stopInfo.durationSeconds
            record.audioSizeBytes = actualSize
            record.updatedAt = dependencies.clock.now()
            try await dependencies.vault.updateRecording(record)
            await updateHUD(.idle)
            await emit(.cancelledSaved(record))
        }
    }

    public func transcribeCancelled(id: UUID) async throws -> RecordingRecord {
        guard var record = try await dependencies.vault.fetchRecording(id: id) else {
            throw VaultError.recordNotFound(id)
        }
        cancelledTranscriptionIDs.remove(id)
        record.status = .recordedPending
        record.retryCount = 0
        record.errorKind = nil
        record.errorMessage = nil
        record.nextRetryAt = nil
        record.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(record)

        return try await transcribeRecord(
            id: id,
            isDelayedRetry: true,
            originalFocusAppBundleId: nil
        )
    }

    public func retryRecording(id: UUID) async throws -> RecordingRecord {
        guard var record = try await dependencies.vault.fetchRecording(id: id) else {
            throw VaultError.recordNotFound(id)
        }
        cancelledTranscriptionIDs.remove(id)
        if record.status == .failedActionRequired || record.status == .cancelledSaved {
            record.retryCount = 0
        }
        record.status = .recordedPending
        record.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(record)

        return try await transcribeRecord(
            id: id,
            isDelayedRetry: true,
            originalFocusAppBundleId: nil
        )
    }

    public func handleConnectivityChange(_ newConnectivity: NetworkConnectivity) async -> [RecordingRecord] {
        let previous = connectivity
        connectivity = newConnectivity

        guard previous == .offline && newConnectivity == .online else {
            return []
        }
        return await handleNetworkBecameReachable()
    }

    public func handleNetworkBecameReachable() async -> [RecordingRecord] {
        connectivity = .online
        guard let pending = try? await dependencies.vault.fetchRetryableRecordings() else {
            return []
        }

        var results: [RecordingRecord] = []
        for record in pending {
            if let updated = try? await retryRecording(id: record.id) {
                results.append(updated)
            }
        }
        return results
    }

    public func processDueRetries() async -> [RecordingRecord] {
        guard connectivity == .online else {
            return []
        }
        let now = dependencies.clock.now()
        guard let pending = try? await dependencies.vault.fetchRetryableRecordings() else {
            return []
        }

        var results: [RecordingRecord] = []
        for record in pending {
            let isDue = record.nextRetryAt.map { $0 <= now } ?? true
            guard isDue else {
                continue
            }
            if let updated = try? await retryRecording(id: record.id) {
                results.append(updated)
            }
        }
        return results
    }

    func clearActiveRecordingContext() {
        activeRecordId = nil
        activeMicDeviceName = nil
        silentWatchdog.reset()
        hotkeyMachine.setMode(.idle)
    }

    func shouldUpdateHUD(for recordId: UUID, isDelayedRetry: Bool) -> Bool {
        if let activeRecordId, activeRecordId != recordId {
            return false
        }
        if isDelayedRetry {
            switch hudState {
            case .recording, .transcribing:
                return false
            case .idle, .retrying, .actionRequired, .completed:
                return true
            }
        }
        return true
    }

    func updateHUD(_ state: HUDState) async {
        hudState = state
        if let onHUDStateChange {
            await onHUDStateChange(state)
        }
    }

    func emit(_ event: DeliveryEvent) async {
        deliveryEvents.append(event)
        if let onDeliveryEvent {
            await onDeliveryEvent(event)
        }
    }
}
