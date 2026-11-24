#if os(macOS)
import AppKit
import FlowmingoCore
import Foundation

extension AppState {
    public func runBootstrapAndInitialLoad() async {
        if let coordinator {
            do {
                let report = try await coordinator.bootstrap()
                let rescuedCount = report.rescuedRecordingIds.count + report.orphanRecordingIds.count
                if rescuedCount > 0 {
                    crashRecoveryBanner = "啟動修復已自動救回 \(rescuedCount) 筆未完成錄音，正在背景補送轉錄。"
                    _ = await coordinator.processDueRetries()
                }
            } catch {
                lastStatusMessage = "啟動檢查失敗：\(error.localizedDescription)"
            }
        }
        await refreshRecords()
        await refreshDictionary()
        Task { [weak self] in
            await self?.runStartupDictionarySyncIfNeeded()
        }
    }

    public func refreshRecords() async {
        guard let vault else {
            return
        }
        do {
            let fetched = try await vault.fetchRecordings(status: nil, searchQuery: nil, limit: nil)
            records = fetched
            storageSummary = Self.computeStorageSummary(for: fetched)
        } catch {
            lastStatusMessage = "載入歷史紀錄失敗：\(error.localizedDescription)"
        }
    }

    public func refreshDictionary() async {
        guard let vault else {
            return
        }
        do {
            dictionaryEntries = try await vault.fetchDictionaryEntries(enabledOnly: false)
        } catch {
            lastStatusMessage = "載入個人字典失敗：\(error.localizedDescription)"
        }
    }

    public func handleHotkeyAction(_ action: HotkeyAction) async {
        guard let coordinator else {
            return
        }
        do {
            switch action {
            case .none:
                return
            case .startPreRoll:
                await audioCapture.startPreRoll()
            case .discardPreRoll:
                await audioCapture.discardPreRoll()
            case .startRecording:
                _ = try await coordinator.startRecording()
            case .stopRecording:
                _ = try await coordinator.stopRecordingAndTranscribe()
            case .cancelRecording:
                try await coordinator.cancelRecording()
            }
        } catch {
            hotkeyManager?.syncMode(.idle)
            lastStatusMessage = "錄音操作失敗：\(error.localizedDescription)"
        }
    }

    public func toggleRecordingManually() {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            if case .recording = self.hudState {
                self.hotkeyManager?.syncMode(.idle)
                do {
                    _ = try await coordinator.stopRecordingAndTranscribe()
                } catch {
                    self.lastStatusMessage = "停止錄音失敗：\(error.localizedDescription)"
                }
            } else {
                do {
                    _ = try await coordinator.startRecording()
                    self.hotkeyManager?.syncMode(.recording)
                } catch {
                    self.hotkeyManager?.syncMode(.idle)
                    self.lastStatusMessage = "開始錄音失敗：\(error.localizedDescription)"
                }
            }
        }
    }

    public func cancelRecordingManually() {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            self.hotkeyManager?.syncMode(.idle)
            do {
                try await coordinator.cancelRecording()
            } catch {
                self.lastStatusMessage = "取消錄音失敗：\(error.localizedDescription)"
            }
        }
    }

    public func retryRecord(id: UUID) {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            do {
                _ = try await coordinator.retryRecording(id: id)
            } catch {
                self.lastStatusMessage = "重試失敗：\(error.localizedDescription)"
            }
            await self.refreshRecords()
        }
    }

    public func cancelTranscriptionOrRetry(id: UUID) {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            do {
                _ = try await coordinator.cancelTranscriptionOrRetry(id: id)
                self.lastStatusMessage = "已停止轉錄／重試，音檔已保留於歷史紀錄。"
            } catch {
                self.lastStatusMessage = "取消失敗：\(error.localizedDescription)"
            }
            await self.refreshRecords()
        }
    }

    public func stopAllPendingRetries() {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            do {
                let stoppedCount = try await coordinator.stopAllPendingRetries()
                if stoppedCount > 0 {
                    self.lastStatusMessage = "已停止 \(stoppedCount) 筆自動重試，音檔皆完整保留於歷史紀錄。"
                }
            } catch {
                self.lastStatusMessage = "停止重試失敗：\(error.localizedDescription)"
            }
            await self.refreshRecords()
        }
    }

    public func transcribeCancelled(id: UUID) {
        Task { [weak self] in
            guard let self, let coordinator = self.coordinator else {
                return
            }
            do {
                _ = try await coordinator.transcribeCancelled(id: id)
            } catch {
                self.lastStatusMessage = "補轉錄失敗：\(error.localizedDescription)"
            }
            await self.refreshRecords()
        }
    }

    public func deleteRecord(id: UUID, mode: AudioDeletionMode) {
        if playbackController.playingRecordId == id {
            playbackController.stop()
        }
        Task { [weak self] in
            guard let self, let vault = self.vault else {
                return
            }
            do {
                try await vault.deleteRecording(id: id, mode: mode)
                await self.refreshRecords()
            } catch {
                self.lastStatusMessage = "刪除失敗：\(error.localizedDescription)"
            }
        }
    }

    /// Explicitly removes audio files ONLY for `.completed` records, keeping text transcripts intact
    /// and never touching failed, retrying, or cancelled recordings.
    public func cleanCompletedAudioOnly() async -> Int {
        guard let vault else {
            return 0
        }
        let completedIds = records
            .filter { $0.status == .completed && $0.audioRelativePath != nil }
            .map(\.id)
        guard !completedIds.isEmpty else {
            return 0
        }
        if let playingId = playbackController.playingRecordId, completedIds.contains(playingId) {
            playbackController.stop()
        }
        do {
            let cleanedCount = try await vault.batchDeleteAudioOnly(ids: completedIds)
            await refreshRecords()
            lastStatusMessage = "已清理 \(cleanedCount) 筆已完成錄音的音檔（文字紀錄完整保留）。"
            return cleanedCount
        } catch {
            lastStatusMessage = "清理音檔失敗：\(error.localizedDescription)"
            return 0
        }
    }

    public func audioURL(for record: RecordingRecord) -> URL? {
        guard let vault, let relativePath = record.audioRelativePath else {
            return nil
        }
        return vault.recordingsDirectoryURL.appendingPathComponent(relativePath)
    }

    public func revealAudioInFinder(for record: RecordingRecord) {
        guard let url = audioURL(for: record),
              FileManager.default.fileExists(atPath: url.path) else {
            lastStatusMessage = "找不到此紀錄的音檔。"
            return
        }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    public func revealRecordingsFolder() {
        guard let vault else {
            return
        }
        NSWorkspace.shared.open(vault.recordingsDirectoryURL)
    }

    public func copyToClipboard(_ text: String) {
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)
        lastStatusMessage = "已複製到剪貼簿。"
    }

    public func saveDictionaryEntry(_ entry: DictionaryEntry) {
        Task { [weak self] in
            guard let self, let vault = self.vault else {
                return
            }
            var updated = entry
            updated.updatedAt = Date()
            updated.deletedAt = nil
            updated.syncStatus = .pendingUpload
            do {
                try await vault.upsertDictionaryEntry(updated)
                await self.refreshDictionary()
            } catch {
                self.lastStatusMessage = "儲存詞條失敗：\(error.localizedDescription)"
            }
        }
    }

    public func deleteDictionaryEntry(id: UUID) {
        Task { [weak self] in
            guard let self, let vault = self.vault else {
                return
            }
            do {
                try await vault.deleteDictionaryEntry(id: id)
                await self.refreshDictionary()
            } catch {
                self.lastStatusMessage = "刪除詞條失敗：\(error.localizedDescription)"
            }
        }
    }

    public func exportDictionaryJSON() throws -> Data {
        let activeEntries = dictionaryEntries.filter { $0.deletedAt == nil }
        let jsonString = try DictionarySyncCodec.encodeEntries(activeEntries)
        return Data(jsonString.utf8)
    }

    public func importDictionaryJSON(from data: Data) async throws -> Int {
        guard let vault else {
            return 0
        }
        let entries = try DictionarySyncCodec.decodeEntries(from: data)
        let activeEntries = entries.filter {
            $0.deletedAt == nil && !$0.term.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        }
        let now = Date()
        for var entry in activeEntries {
            entry.term = entry.term.trimmingCharacters(in: .whitespacesAndNewlines)
            entry.updatedAt = now
            entry.deletedAt = nil
            entry.syncStatus = .pendingUpload
            try await vault.upsertDictionaryEntry(entry)
        }
        await refreshDictionary()
        return activeEntries.count
    }

    public static func computeStorageSummary(for records: [RecordingRecord]) -> StorageSummary {
        var totalBytes: Int64 = 0
        var completedBytes: Int64 = 0
        var protectedBytes: Int64 = 0
        var completedCount = 0
        var protectedCount = 0

        for record in records where record.audioRelativePath != nil {
            let size = max(0, record.audioSizeBytes)
            totalBytes += size
            if record.status == .completed {
                completedBytes += size
                completedCount += 1
            } else {
                protectedBytes += size
                protectedCount += 1
            }
        }

        return StorageSummary(
            totalAudioBytes: totalBytes,
            completedAudioBytes: completedBytes,
            protectedAudioBytes: protectedBytes,
            completedAudioCount: completedCount,
            protectedAudioCount: protectedCount
        )
    }
}
#endif
