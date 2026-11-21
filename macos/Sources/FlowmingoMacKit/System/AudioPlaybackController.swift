#if os(macOS)
import AVFoundation
import Combine
import Foundation

/// AVAudioPlayer wrapper for inline History audio playback.
@MainActor
public final class AudioPlaybackController: ObservableObject {
    @Published public private(set) var playingRecordId: UUID?
    @Published public private(set) var isPlaying = false
    @Published public private(set) var currentTime: TimeInterval = 0
    @Published public private(set) var duration: TimeInterval = 0
    @Published public private(set) var errorMessage: String?

    private var player: AVAudioPlayer?
    private var delegateBridge: PlaybackDelegateBridge?
    nonisolated(unsafe) private var progressTask: Task<Void, Never>?

    public init() {}

    deinit {
        progressTask?.cancel()
    }

    public func togglePlay(recordId: UUID, url: URL) {
        if playingRecordId == recordId, let player {
            if player.isPlaying {
                player.pause()
                isPlaying = false
                progressTask?.cancel()
            } else {
                player.play()
                isPlaying = true
                startProgressLoop()
            }
            return
        }

        stop()
        errorMessage = nil

        guard FileManager.default.fileExists(atPath: url.path) else {
            errorMessage = "找不到音檔，可能已被移動或刪除。"
            return
        }

        do {
            let newPlayer = try AVAudioPlayer(contentsOf: url)
            let bridge = PlaybackDelegateBridge { [weak self] in
                Task { @MainActor [weak self] in
                    self?.stop()
                }
            }
            newPlayer.delegate = bridge
            newPlayer.prepareToPlay()
            guard newPlayer.play() else {
                errorMessage = "無法開始播放此音檔。"
                return
            }

            player = newPlayer
            delegateBridge = bridge
            playingRecordId = recordId
            duration = newPlayer.duration
            currentTime = 0
            isPlaying = true
            startProgressLoop()
        } catch {
            errorMessage = "音檔播放失敗：\(error.localizedDescription)"
        }
    }

    public func seek(to seconds: TimeInterval) {
        guard let player else {
            return
        }
        let clamped = min(max(0, seconds), player.duration)
        player.currentTime = clamped
        currentTime = clamped
    }

    public func stop() {
        progressTask?.cancel()
        progressTask = nil
        player?.stop()
        player = nil
        delegateBridge = nil
        playingRecordId = nil
        isPlaying = false
        currentTime = 0
        duration = 0
    }

    private func startProgressLoop() {
        progressTask?.cancel()
        progressTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(100))
                guard let self, let player = self.player, player.isPlaying else {
                    break
                }
                self.currentTime = player.currentTime
            }
        }
    }
}

private final class PlaybackDelegateBridge: NSObject, AVAudioPlayerDelegate, Sendable {
    private let onFinish: @Sendable () -> Void

    init(onFinish: @escaping @Sendable () -> Void) {
        self.onFinish = onFinish
    }

    func audioPlayerDidFinishPlaying(_ player: AVAudioPlayer, successfully flag: Bool) {
        onFinish()
    }
}
#endif
