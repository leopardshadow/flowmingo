#if os(macOS)
import FlowmingoCore
import Foundation

extension AppState {
    func handleHUDUpdate(_ nextState: HUDState) {
        hudAutoHideTask?.cancel()
        hudState = nextState

        switch nextState {
        case .idle:
            stopRecordingTimer()
            isSilentWarningActive = false
            hudWindowController?.hide()
        case .recording(_, let micName, let silentWarning):
            if let micName, !micName.isEmpty {
                activeMicName = micName
            }
            isSilentWarningActive = silentWarning
            startRecordingTimerIfNeeded()
            hudWindowController?.show()
            scheduleHUDResize()
        case .transcribing:
            stopRecordingTimer()
            isSilentWarningActive = false
            hudWindowController?.show()
            scheduleHUDResize()
        case .retrying, .actionRequired:
            stopRecordingTimer()
            isSilentWarningActive = false
            hudWindowController?.show()
            scheduleHUDResize()
        case .completed:
            stopRecordingTimer()
            isSilentWarningActive = false
            hudWindowController?.show()
            scheduleHUDResize()
            scheduleHUDAutoHide(afterSeconds: 1.4)
        }
    }

    func handleDeliveryEvent(_ event: DeliveryEvent) {
        Task { [weak self] in
            await self?.refreshRecords()
        }

        switch event {
        case .pasted:
            lastStatusMessage = "已整理並自動貼上文字。"
        case .showCopyPopup(let record):
            presentNoInputPopup(
                record: record,
                title: "未偵測到可輸入框",
                subtitle: "已安全保存至歷史紀錄，請點擊下方按鈕複製。"
            )
        case .showDelayedNotification(let record):
            presentNoInputPopup(
                record: record,
                title: "背景補轉錄已完成",
                subtitle: "避免干擾目前視窗，請手動點擊複製結果。"
            )
        case .cancelledDiscarded:
            lastStatusMessage = "錄音未滿 2 秒，已取消並清理。"
        case .cancelledSaved:
            lastStatusMessage = "已取消錄音，音檔已保留於歷史紀錄（可隨時一鍵轉成文字）。"
        case .transcriptionScheduledForRetry(_, let errorKind):
            lastStatusMessage = errorKind.userFacingSummary
            scheduleHUDAutoHide(afterSeconds: 6.0)
        case .transcriptionActionRequired(_, let errorKind):
            lastStatusMessage = errorKind.userFacingSummary
        }
    }

    func scheduleHUDResize() {
        Task { @MainActor [weak self] in
            self?.hudWindowController?.resizeAndPosition()
        }
    }

    func startAudioMeterStream() {
        audioMeterTask?.cancel()
        guard let coordinator else {
            return
        }
        let stream = audioCapture.makeSampleStream()
        audioMeterTask = Task { [weak self] in
            for await packet in stream {
                if Task.isCancelled {
                    break
                }
                let snapshot = await coordinator.ingestAudioLevel(
                    samples: packet.samples,
                    timestamp: packet.timestamp
                )
                guard let self else {
                    break
                }
                self.applyMeterSnapshot(snapshot)
            }
        }
    }

    func startRetryLoop() {
        retryLoopTask?.cancel()
        retryLoopTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(2))
                guard let self, let coordinator = self.coordinator else {
                    break
                }
                let updated = await coordinator.processDueRetries()
                if !updated.isEmpty {
                    await self.refreshRecords()
                }
            }
        }
    }

    private func presentNoInputPopup(record: RecordingRecord, title: String, subtitle: String) {
        noInputPopup = NoInputPopupState(record: record, title: title, subtitle: subtitle)
        noInputWindowController?.show()
    }

    private func applyMeterSnapshot(_ snapshot: AudioMeterSnapshot) {
        var next = waveformLevels
        if !next.isEmpty {
            next.removeFirst()
        }
        next.append(max(0.06, snapshot.normalizedLevel))
        waveformLevels = next
        if isSilentWarningActive != snapshot.isSilentWarningActive {
            isSilentWarningActive = snapshot.isSilentWarningActive
            scheduleHUDResize()
        }
    }

    private func startRecordingTimerIfNeeded() {
        guard elapsedTimerTask == nil else {
            return
        }
        recordingElapsedSeconds = 0
        waveformLevels = Array(repeating: 0.06, count: 24)
        let startTime = Date()
        elapsedTimerTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(100))
                guard let self else {
                    break
                }
                self.recordingElapsedSeconds = Date().timeIntervalSince(startTime)
            }
        }
    }

    private func stopRecordingTimer() {
        elapsedTimerTask?.cancel()
        elapsedTimerTask = nil
    }

    private func scheduleHUDAutoHide(afterSeconds seconds: Double) {
        hudAutoHideTask?.cancel()
        hudAutoHideTask = Task { [weak self] in
            try? await Task.sleep(for: .milliseconds(Int(seconds * 1_000)))
            guard !Task.isCancelled, let self else {
                return
            }
            if case .recording = self.hudState {
                return
            }
            if case .transcribing = self.hudState {
                return
            }
            self.hudState = .idle
            self.hudWindowController?.hide()
        }
    }
}
#endif
