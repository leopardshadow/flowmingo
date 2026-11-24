import Foundation

private struct PreparedUploadAudio {
    let data: Data
    let format: AudioFormat
    let tempCompressedURL: URL?
}

extension DictationCoordinator {
    func validatedAudioSizeBytes(for record: RecordingRecord, reportedSize: Int64) async -> Int64 {
        guard let relativePath = record.audioRelativePath else {
            return 0
        }
        let url = await dependencies.vault.audioFileURL(for: relativePath)
        guard FileManager.default.fileExists(atPath: url.path),
              let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
              let sizeNumber = attributes[.size] as? NSNumber else {
            return 0
        }
        let diskSize = sizeNumber.int64Value
        return diskSize > 0 ? diskSize : min(0, reportedSize)
    }

    public func cancelTranscriptionOrRetry(id: UUID) async throws -> RecordingRecord? {
        if let activeTask = activeTranscriptionTasks[id] {
            cancelledTranscriptionIDs.insert(id)
            activeTask.cancel()
        }

        guard var record = try await dependencies.vault.fetchRecording(id: id) else {
            await clearHUDIfShowing(recordId: id)
            return nil
        }

        let cancellableStatuses: Set<RecordingStatus> = [
            .recordedPending, .transcribing, .retryingScheduled, .failedActionRequired
        ]
        guard cancellableStatuses.contains(record.status) else {
            return record
        }

        record.status = .cancelledSaved
        record.errorKind = nil
        record.errorMessage = nil
        record.nextRetryAt = nil
        record.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(record)

        await clearHUDIfShowing(recordId: id)
        await emit(.cancelledSaved(record))
        return record
    }

    public func stopAllPendingRetries() async throws -> Int {
        for (id, task) in activeTranscriptionTasks {
            cancelledTranscriptionIDs.insert(id)
            task.cancel()
        }

        let targetStatuses: [RecordingStatus] = [.retryingScheduled, .transcribing, .recordedPending]
        var stoppedIds: Set<UUID> = []
        for status in targetStatuses {
            let matching = try await dependencies.vault.fetchRecordings(
                status: status,
                searchQuery: nil,
                limit: nil
            )
            for var record in matching where !stoppedIds.contains(record.id) {
                record.status = .cancelledSaved
                record.errorKind = nil
                record.errorMessage = nil
                record.nextRetryAt = nil
                record.updatedAt = dependencies.clock.now()
                try await dependencies.vault.updateRecording(record)
                stoppedIds.insert(record.id)
            }
        }

        switch hudState {
        case .transcribing, .retrying:
            await updateHUD(.idle)
        default:
            break
        }

        return stoppedIds.count
    }

    func transcribeRecord(
        id: UUID,
        isDelayedRetry: Bool,
        originalFocusAppBundleId: String?
    ) async throws -> RecordingRecord {
        let task = Task { [self] in
            try await self.runTranscriptionAttempt(
                id: id,
                isDelayedRetry: isDelayedRetry,
                originalFocusAppBundleId: originalFocusAppBundleId
            )
        }
        activeTranscriptionTasks[id] = task
        defer {
            activeTranscriptionTasks.removeValue(forKey: id)
            cancelledTranscriptionIDs.remove(id)
        }
        return try await task.value
    }

    private func runTranscriptionAttempt(
        id: UUID,
        isDelayedRetry: Bool,
        originalFocusAppBundleId: String?
    ) async throws -> RecordingRecord {
        guard var record = try await dependencies.vault.fetchRecording(id: id) else {
            throw VaultError.recordNotFound(id)
        }

        record.status = .transcribing
        record.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(record)
        if !isDelayedRetry && shouldUpdateHUD(for: record.id, isDelayedRetry: false) {
            await updateHUD(.transcribing(recordId: record.id))
        }

        var tempCompressedURL: URL?
        do {
            let prepared = try await prepareUploadAudio(for: record)
            tempCompressedURL = prepared.tempCompressedURL

            if Task.isCancelled || cancelledTranscriptionIDs.contains(id) {
                return try await finalizeCancelledTranscription(record: record, tempCompressedURL: tempCompressedURL)
            }

            let result = try await executeTranscriptionRequest(prepared: prepared)

            if Task.isCancelled || cancelledTranscriptionIDs.contains(id) {
                return try await finalizeCancelledTranscription(record: record, tempCompressedURL: tempCompressedURL)
            }

            let completed = try await persistCompletionAndPromoteAudio(
                record: record,
                result: result,
                tempCompressedURL: tempCompressedURL
            )
            await deliverOutput(
                record: completed,
                isDelayedRetry: isDelayedRetry,
                originalFocusAppBundleId: originalFocusAppBundleId
            )
            return completed
        } catch {
            if error is CancellationError || Task.isCancelled || cancelledTranscriptionIDs.contains(id) {
                return try await finalizeCancelledTranscription(record: record, tempCompressedURL: tempCompressedURL)
            }
            if let tempCompressedURL {
                try? FileManager.default.removeItem(at: tempCompressedURL)
            }
            return try await handleTranscriptionFailure(
                record: record,
                error: error,
                isDelayedRetry: isDelayedRetry
            )
        }
    }

    private func finalizeCancelledTranscription(
        record: RecordingRecord,
        tempCompressedURL: URL?
    ) async throws -> RecordingRecord {
        if let tempCompressedURL {
            try? FileManager.default.removeItem(at: tempCompressedURL)
        }
        if let existing = try await dependencies.vault.fetchRecording(id: record.id),
           existing.status == .cancelledSaved {
            await clearHUDIfShowing(recordId: record.id)
            return existing
        }
        var cancelled = record
        cancelled.status = .cancelledSaved
        cancelled.errorKind = nil
        cancelled.errorMessage = nil
        cancelled.nextRetryAt = nil
        cancelled.updatedAt = dependencies.clock.now()
        try await dependencies.vault.updateRecording(cancelled)
        await clearHUDIfShowing(recordId: record.id)
        return cancelled
    }

    private func clearHUDIfShowing(recordId: UUID) async {
        switch hudState {
        case .transcribing(let currentId) where currentId == recordId:
            await updateHUD(.idle)
        case .retrying(let currentId, _, _, _) where currentId == recordId:
            await updateHUD(.idle)
        case .actionRequired(let currentId, _, _) where currentId == recordId:
            await updateHUD(.idle)
        default:
            break
        }
    }

    private func prepareUploadAudio(for record: RecordingRecord) async throws -> PreparedUploadAudio {
        guard let relativePath = record.audioRelativePath,
              let format = record.audioFormat else {
            throw TranscriptionError(kind: .audioCorrupted, message: "Audio path missing")
        }

        let sourceURL = await dependencies.vault.audioFileURL(for: relativePath)

        // B2: Compress .caf to a temporary .tmp.m4a BEFORE uploading to Gemini (audio/mp4),
        // keeping the original .caf untouched until completion DB write succeeds.
        if format == .caf, let compressor = dependencies.audioCompressor {
            let tempRelativePath = "\(record.id.uuidString).tmp.m4a"
            let tempURL = await dependencies.vault.audioFileURL(for: tempRelativePath)
            try? FileManager.default.removeItem(at: tempURL)

            do {
                try await compressor.compressToM4A(sourceURL: sourceURL, destinationURL: tempURL)
                let compressedData = try Data(contentsOf: tempURL)
                if !compressedData.isEmpty {
                    return PreparedUploadAudio(
                        data: compressedData,
                        format: .m4a,
                        tempCompressedURL: tempURL
                    )
                }
                try? FileManager.default.removeItem(at: tempURL)
            } catch {
                try? FileManager.default.removeItem(at: tempURL)
            }
        }

        let originalData: Data
        do {
            originalData = try Data(contentsOf: sourceURL)
        } catch {
            throw TranscriptionError(kind: .audioCorrupted, message: "Unable to read audio file on disk")
        }

        guard !originalData.isEmpty else {
            throw TranscriptionError(kind: .audioCorrupted, message: "Audio file is empty")
        }

        return PreparedUploadAudio(data: originalData, format: format, tempCompressedURL: nil)
    }

    private func executeTranscriptionRequest(prepared: PreparedUploadAudio) async throws -> TranscriptionResult {
        guard let apiKey = await dependencies.apiKeyProvider.currentAPIKey(),
              !apiKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw TranscriptionError(kind: .authInvalid, message: "Gemini API Key is not configured")
        }

        let dictionary = try await dependencies.vault.fetchDictionaryEntries(enabledOnly: true)
        let request = TranscriptionRequest(
            audioData: prepared.data,
            audioFormat: prepared.format,
            dictionaryEntries: dictionary,
            apiKey: apiKey
        )
        return try await dependencies.provider.transcribe(request)
    }

    private func persistCompletionAndPromoteAudio(
        record: RecordingRecord,
        result: TranscriptionResult,
        tempCompressedURL: URL?
    ) async throws -> RecordingRecord {
        var completed = record
        completed.status = .completed
        completed.rawTranscript = result.rawTranscript
        completed.polishedText = result.polishedText
        completed.detectedLanguages = result.detectedLanguages
        completed.providerId = result.providerId
        completed.latencyMs = result.latencyMs
        completed.errorKind = nil
        completed.errorMessage = nil
        completed.nextRetryAt = nil
        completed.updatedAt = dependencies.clock.now()

        // Zero Audio Loss Invariant 5: DB-First before any paste/popup or audio file swap.
        try await dependencies.vault.updateRecording(completed)

        if let tempCompressedURL, completed.audioFormat == .caf {
            let finalRelativePath = "\(completed.id.uuidString).m4a"
            let finalURL = await dependencies.vault.audioFileURL(for: finalRelativePath)
            do {
                try promoteTempFile(from: tempCompressedURL, to: finalURL)
                completed = try await dependencies.vault.swapAudioFile(
                    recordingId: completed.id,
                    newRelativePath: finalRelativePath,
                    newFormat: .m4a
                )
            } catch {
                try? FileManager.default.removeItem(at: tempCompressedURL)
                // Safe fallback: preserve original .caf without failing completed transcript.
            }
        }
        return completed
    }

    private func promoteTempFile(from tempURL: URL, to finalURL: URL) throws {
        let fileManager = FileManager.default
        if fileManager.fileExists(atPath: finalURL.path) {
            try fileManager.removeItem(at: finalURL)
        }
        try fileManager.moveItem(at: tempURL, to: finalURL)
    }

    private func deliverOutput(
        record: RecordingRecord,
        isDelayedRetry: Bool,
        originalFocusAppBundleId: String?
    ) async {
        if shouldUpdateHUD(for: record.id, isDelayedRetry: isDelayedRetry) {
            await updateHUD(.completed(recordId: record.id))
        }

        if isDelayedRetry {
            await emit(.showDelayedNotification(record))
            return
        }

        let currentFocus = await dependencies.focusDetector.currentFocus()
        if let originalFocusAppBundleId, currentFocus.appBundleId != originalFocusAppBundleId {
            await emit(.showDelayedNotification(record))
            return
        }

        guard currentFocus.isTextInputFocused else {
            await emit(.showCopyPopup(record))
            return
        }

        do {
            try await dependencies.textInserter.insertText(record.polishedText ?? "")
            await emit(.pasted(record))
        } catch {
            await emit(.showCopyPopup(record))
        }
    }

    private func handleTranscriptionFailure(
        record: RecordingRecord,
        error: Error,
        isDelayedRetry: Bool
    ) async throws -> RecordingRecord {
        let transcriptionError = GeminiAudioProvider.mapTransportError(error)
        let now = dependencies.clock.now()
        let decision = dependencies.retryPolicy.decide(
            errorKind: transcriptionError.kind,
            currentRetryCount: record.retryCount,
            now: now
        )

        var updated = record
        updated.status = decision.nextStatus
        updated.errorKind = transcriptionError.kind
        updated.errorMessage = transcriptionError.message
        updated.nextRetryAt = decision.nextRetryAt
        updated.updatedAt = now
        if decision.nextStatus == .retryingScheduled {
            updated.retryCount += 1
        }
        try await dependencies.vault.updateRecording(updated)

        let canUpdateHUD = shouldUpdateHUD(for: updated.id, isDelayedRetry: isDelayedRetry)
        if decision.nextStatus == .retryingScheduled {
            if canUpdateHUD {
                await updateHUD(.retrying(
                    recordId: updated.id,
                    errorKind: transcriptionError.kind,
                    errorMessage: transcriptionError.message,
                    nextRetryAt: decision.nextRetryAt
                ))
            }
            await emit(.transcriptionScheduledForRetry(record: updated, errorKind: transcriptionError.kind))
        } else {
            if canUpdateHUD {
                await updateHUD(.actionRequired(
                    recordId: updated.id,
                    errorKind: transcriptionError.kind,
                    errorMessage: transcriptionError.message
                ))
            }
            await emit(.transcriptionActionRequired(record: updated, errorKind: transcriptionError.kind))
        }

        return updated
    }
}
