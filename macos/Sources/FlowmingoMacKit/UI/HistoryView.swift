#if os(macOS)
import AppKit
import FlowmingoCore
import SwiftUI

public enum HistoryFilter: String, CaseIterable, Identifiable {
    case all = "全部"
    case pendingRetry = "待重試"
    case cancelled = "已取消"
    case completed = "已完成"

    public var id: String { rawValue }

    func matches(_ record: RecordingRecord) -> Bool {
        switch self {
        case .all:
            return true
        case .pendingRetry:
            return record.status == .retryingScheduled
                || record.status == .failedActionRequired
                || record.status == .recordedPending
                || record.status == .transcribing
        case .cancelled:
            return record.status == .cancelledSaved
        case .completed:
            return record.status == .completed
        }
    }
}

public struct HistoryView: View {
    @ObservedObject var appState: AppState
    @State private var searchText = ""
    @State private var selectedFilter: HistoryFilter = .all
    @State private var pendingDeletion: (record: RecordingRecord, mode: AudioDeletionMode)?

    public init(appState: AppState) {
        self.appState = appState
    }

    public var body: some View {
        VStack(spacing: 0) {
            toolbarHeader
            Divider()
            if let banner = appState.crashRecoveryBanner {
                crashRecoveryBannerView(banner)
            }
            if filteredRecords.isEmpty {
                emptyStateView
            } else {
                ScrollView {
                    LazyVStack(spacing: 12) {
                        ForEach(filteredRecords) { record in
                            HistoryRecordCard(
                                record: record,
                                appState: appState,
                                playback: appState.playbackController,
                                onRequestDelete: { mode in
                                    pendingDeletion = (record, mode)
                                }
                            )
                        }
                    }
                    .padding(16)
                }
            }
        }
        .task {
            await appState.refreshRecords()
        }
        .alert(
            deletionAlertTitle,
            isPresented: Binding(
                get: { pendingDeletion != nil },
                set: { isPresented in
                    if !isPresented {
                        pendingDeletion = nil
                    }
                }
            ),
            presenting: pendingDeletion
        ) { target in
            Button("取消", role: .cancel) {
                pendingDeletion = nil
            }
            Button("確認刪除", role: .destructive) {
                appState.deleteRecord(id: target.record.id, mode: target.mode)
                pendingDeletion = nil
            }
        } message: { target in
            Text(deletionAlertMessage(for: target.mode))
        }
    }

    private var filteredRecords: [RecordingRecord] {
        let query = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return appState.records.filter { record in
            guard selectedFilter.matches(record) else {
                return false
            }
            guard !query.isEmpty else {
                return true
            }
            let polished = (record.polishedText ?? "").lowercased()
            let raw = (record.rawTranscript ?? "").lowercased()
            let errorText = (record.errorMessage ?? "").lowercased()
            return polished.contains(query) || raw.contains(query) || errorText.contains(query)
        }
    }

    private var toolbarHeader: some View {
        HStack(spacing: 12) {
            HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .foregroundStyle(.secondary)
                TextField("搜尋潤飾後文字或原始逐字稿...", text: $searchText)
                    .textFieldStyle(.plain)
                if !searchText.isEmpty {
                    Button {
                        searchText = ""
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(Color(nsColor: .controlBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))

            Picker("篩選狀態", selection: $selectedFilter) {
                ForEach(HistoryFilter.allCases) { filter in
                    Text(filter.rawValue).tag(filter)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(maxWidth: 300)

            Button {
                Task { await appState.refreshRecords() }
            } label: {
                Image(systemName: "arrow.clockwise")
            }
            .help("重新整理")
        }
        .padding(14)
    }

    private func crashRecoveryBannerView(_ message: String) -> some View {
        HStack(spacing: 8) {
            Image(systemName: "lifepreserver.fill")
                .foregroundStyle(.orange)
            Text(message)
                .font(.caption)
            Spacer()
            Button("關閉") {
                appState.crashRecoveryBanner = nil
            }
            .buttonStyle(.borderless)
            .font(.caption)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 8)
        .background(Color.orange.opacity(0.12))
    }

    private var emptyStateView: some View {
        VStack(spacing: 10) {
            Spacer()
            Image(systemName: "waveform.and.mic")
                .font(.system(size: 36))
                .foregroundStyle(.secondary)
            Text("目前沒有符合條件的錄音紀錄")
                .font(.headline)
            Text("按下 Right Option (⌥) 即可開始錄音，所有錄音與雙軌逐字稿皆會安全保存於此。")
                .font(.caption)
                .foregroundStyle(.secondary)
            Spacer()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var deletionAlertTitle: String {
        guard let mode = pendingDeletion?.mode else {
            return "確認刪除"
        }
        switch mode {
        case .deleteRecordAndAudio:
            return "刪除整筆紀錄與音檔？"
        case .deleteAudioOnly:
            return "僅刪除音檔（保留文字紀錄）？"
        }
    }

    private func deletionAlertMessage(for mode: AudioDeletionMode) -> String {
        switch mode {
        case .deleteRecordAndAudio:
            return "此操作將永久移除此筆文字紀錄與對應的本機音檔，無法復原。"
        case .deleteAudioOnly:
            return "此操作將移除本機音檔以釋放磁碟空間，潤飾後文字與原始逐字稿將完整保留。"
        }
    }
}

private struct HistoryRecordCard: View {
    let record: RecordingRecord
    @ObservedObject var appState: AppState
    @ObservedObject var playback: AudioPlaybackController
    let onRequestDelete: (AudioDeletionMode) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            headerRow
            if (record.errorKind != nil || record.errorMessage != nil) && record.status != .completed {
                errorBanner(record.errorMessage ?? "")
            }
            dualTrackTextSection
            if record.audioRelativePath != nil {
                audioPlayerBar
            }
            footerActions
        }
        .padding(14)
        .background(Color(nsColor: .controlBackgroundColor))
        .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(Color.primary.opacity(0.08), lineWidth: 1)
        )
    }

    private var headerRow: some View {
        HStack(spacing: 8) {
            statusBadge
            Text(record.createdAt.formatted(date: .abbreviated, time: .shortened))
                .font(.caption)
                .foregroundStyle(.secondary)
            Text("·")
                .foregroundStyle(.secondary)
            Text(Self.formatDuration(record.durationSeconds))
                .font(.caption.monospacedDigit())
                .foregroundStyle(.secondary)
            if let mic = record.micDeviceName, !mic.isEmpty {
                Text("· \(mic)")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
            Spacer()
            if record.audioSizeBytes > 0, let format = record.audioFormat {
                Text("\(format.rawValue.uppercased()) · \(Self.formatBytes(record.audioSizeBytes))")
                    .font(.caption2.monospacedDigit())
                    .foregroundStyle(.secondary)
            }
        }
    }

    private var statusBadge: some View {
        let descriptor = Self.statusDescriptor(for: record.status)
        return Text(descriptor.label)
            .font(.caption2.weight(.semibold))
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(descriptor.color.opacity(0.16))
            .foregroundStyle(descriptor.color)
            .clipShape(Capsule())
    }

    private func errorBanner(_ message: String) -> some View {
        HStack(spacing: 6) {
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundStyle(record.status == .failedActionRequired ? .red : .orange)
            Text(record.errorKind?.userFacingSummary ?? message)
                .font(.caption)
                .foregroundStyle(.primary)
            Spacer()
            if record.retryCount > 0 {
                Text("已重試 \(record.retryCount) 次")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(8)
        .background((record.status == .failedActionRequired ? Color.red : Color.orange).opacity(0.1))
        .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    @ViewBuilder
    private var dualTrackTextSection: some View {
        if record.polishedText != nil || record.rawTranscript != nil {
            VStack(alignment: .leading, spacing: 8) {
                if let polished = record.polishedText, !polished.isEmpty {
                    textTrackBlock(title: "潤飾後文字", text: polished, isPrimary: true)
                }
                if let raw = record.rawTranscript, !raw.isEmpty {
                    textTrackBlock(title: "原始逐字稿", text: raw, isPrimary: false)
                }
            }
        } else {
            Text(record.status == .cancelledSaved
                ? "錄音已取消並保留音檔，可隨時點擊下方「轉成文字」。"
                : "尚未完成轉錄，音檔已安全保存於本機。")
                .font(.callout)
                .foregroundStyle(.secondary)
        }
    }

    private func textTrackBlock(title: String, text: String, isPrimary: Bool) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title)
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(isPrimary ? Color.accentColor : Color.secondary)
                Spacer()
                Button {
                    appState.copyToClipboard(text)
                } label: {
                    Label("複製", systemImage: "doc.on.doc")
                        .font(.caption)
                }
                .buttonStyle(.borderless)
            }
            Text(text)
                .font(isPrimary ? .body : .callout)
                .foregroundStyle(isPrimary ? .primary : .secondary)
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(10)
        .background(Color(nsColor: .textBackgroundColor).opacity(isPrimary ? 0.9 : 0.55))
        .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private var audioPlayerBar: some View {
        let isThisPlaying = playback.playingRecordId == record.id && playback.isPlaying
        let total = playback.playingRecordId == record.id
            ? max(playback.duration, 0.1)
            : max(record.durationSeconds, 0.1)
        let current = playback.playingRecordId == record.id ? playback.currentTime : 0

        return HStack(spacing: 10) {
            Button {
                if let url = appState.audioURL(for: record) {
                    playback.togglePlay(recordId: record.id, url: url)
                }
            } label: {
                Image(systemName: isThisPlaying ? "pause.circle.fill" : "play.circle.fill")
                    .font(.title3)
            }
            .buttonStyle(.plain)

            Slider(
                value: Binding(
                    get: { current },
                    set: { newValue in
                        if playback.playingRecordId == record.id {
                            playback.seek(to: newValue)
                        }
                    }
                ),
                in: 0...total
            )
            .disabled(playback.playingRecordId != record.id)

            Text("\(Self.formatDuration(current)) / \(Self.formatDuration(total))")
                .font(.caption2.monospacedDigit())
                .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(Color.primary.opacity(0.04))
        .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private var footerActions: some View {
        HStack(spacing: 8) {
            if record.status == .cancelledSaved {
                Button("轉成文字") {
                    appState.transcribeCancelled(id: record.id)
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.small)
            } else if record.status == .retryingScheduled {
                Button("立即重試") {
                    appState.retryRecord(id: record.id)
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
                .controlSize(.small)

                Button("停止重試") {
                    appState.cancelTranscriptionOrRetry(id: record.id)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
            } else if record.status == .failedActionRequired {
                Button("立即重試") {
                    appState.retryRecord(id: record.id)
                }
                .buttonStyle(.borderedProminent)
                .tint(.orange)
                .controlSize(.small)
            } else if record.status == .transcribing || record.status == .recordedPending {
                Button("取消轉錄") {
                    appState.cancelTranscriptionOrRetry(id: record.id)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
            }

            if record.audioRelativePath != nil {
                Button("在 Finder 中顯示") {
                    appState.revealAudioInFinder(for: record)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
            }

            Spacer()

            Menu("刪除") {
                if record.audioRelativePath != nil {
                    Button("僅刪除音檔（保留文字紀錄）") {
                        onRequestDelete(.deleteAudioOnly)
                    }
                }
                Button("刪除整筆紀錄與音檔", role: .destructive) {
                    onRequestDelete(.deleteRecordAndAudio)
                }
            }
            .menuStyle(.borderlessButton)
            .fixedSize()
        }
    }

    private static func statusDescriptor(for status: RecordingStatus) -> (label: String, color: Color) {
        switch status {
        case .recording:
            return ("錄音中", .red)
        case .cancelledSaved:
            return ("已取消（保留音檔）", .secondary)
        case .recordedPending:
            return ("等待轉錄", .blue)
        case .transcribing:
            return ("轉錄中", .blue)
        case .retryingScheduled:
            return ("待重試", .orange)
        case .failedActionRequired:
            return ("需人工處理", .red)
        case .completed:
            return ("已完成", .green)
        }
    }

    private static func formatDuration(_ seconds: TimeInterval) -> String {
        let total = max(0, Int(seconds.rounded()))
        return String(format: "%02d:%02d", total / 60, total % 60)
    }

    private static func formatBytes(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }
}
#endif
