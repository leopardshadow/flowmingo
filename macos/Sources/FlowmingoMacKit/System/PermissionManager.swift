#if os(macOS)
import AppKit
import ApplicationServices
import AVFoundation
import Combine
import CoreGraphics
import Foundation

public enum PermissionStatus: String, Sendable, Equatable {
    case granted
    case denied
    case notDetermined
}

/// Checks, requests, and links System Settings panes for macOS permissions required by Flowmingo.
@MainActor
public final class PermissionManager: ObservableObject {
    @Published public private(set) var microphoneStatus: PermissionStatus = .notDetermined
    @Published public private(set) var accessibilityGranted = false
    @Published public private(set) var inputMonitoringGranted = false

    public var allPermissionsGranted: Bool {
        microphoneStatus == .granted && accessibilityGranted && inputMonitoringGranted
    }

    public init() {
        refresh()
    }

    public func refresh() {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            microphoneStatus = .granted
        case .denied, .restricted:
            microphoneStatus = .denied
        case .notDetermined:
            microphoneStatus = .notDetermined
        @unknown default:
            microphoneStatus = .notDetermined
        }

        accessibilityGranted = AXIsProcessTrusted()
        inputMonitoringGranted = CGPreflightListenEventAccess()
    }

    public func requestMicrophoneAccess() async -> Bool {
        let granted = await AVCaptureDevice.requestAccess(for: .audio)
        refresh()
        return granted
    }

    public func requestAccessibilityPrompt() {
        let options = ["AXTrustedCheckOptionPrompt": true] as CFDictionary
        let granted = AXIsProcessTrustedWithOptions(options)
        refresh()
        if !granted {
            openAccessibilitySettings()
        }
    }

    public func requestInputMonitoringPrompt() {
        let granted = CGRequestListenEventAccess()
        refresh()
        if !granted {
            openInputMonitoringSettings()
        }
    }

    public func openMicrophoneSettings() {
        openPrivacyPane("Privacy_Microphone")
    }

    public func openAccessibilitySettings() {
        openPrivacyPane("Privacy_Accessibility")
    }

    public func openInputMonitoringSettings() {
        openPrivacyPane("Privacy_ListenEvent")
    }

    private func openPrivacyPane(_ anchor: String) {
        let urlString = "x-apple.systempreferences:com.apple.preference.security?\(anchor)"
        guard let url = URL(string: urlString) else {
            return
        }
        NSWorkspace.shared.open(url)
    }
}
#endif
