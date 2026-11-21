#if os(macOS)
import CoreGraphics
import FlowmingoCore
import Foundation

/// Global CGEventTap listener for Right Option (keyCode 61) tap-to-toggle and Esc (keyCode 53) cancel.
public final class MacHotkeyManager: @unchecked Sendable {
    public typealias ActionHandler = @Sendable (HotkeyAction) -> Void
    public typealias PreRollHandler = @Sendable (Bool) -> Void

    private static let rightOptionDeviceMask: UInt64 = 0x00000040
    private static let leftOptionDeviceMask: UInt64 = 0x00000020

    private let lock = NSLock()
    private var machine: HotkeyStateMachine
    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var isListenOnly = false
    private let onAction: ActionHandler
    private let onPreRollChange: PreRollHandler?

    public var isRunning: Bool {
        withLock { eventTap != nil }
    }

    public init(
        maxTapDuration: TimeInterval = 0.45,
        onPreRollChange: PreRollHandler? = nil,
        onAction: @escaping ActionHandler
    ) {
        self.machine = HotkeyStateMachine(maxTapDuration: maxTapDuration)
        self.onPreRollChange = onPreRollChange
        self.onAction = onAction
    }

    deinit {
        stop()
    }

    @discardableResult
    public func start() -> Bool {
        if isRunning {
            return true
        }

        let mask: CGEventMask = (CGEventMask(1) << CGEventType.flagsChanged.rawValue)
            | (CGEventMask(1) << CGEventType.keyDown.rawValue)
        let userInfo = Unmanaged.passUnretained(self).toOpaque()

        var listenOnly = false
        var createdTap = CGEvent.tapCreate(
            tap: .cgSessionEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: mask,
            callback: hotkeyEventTapCallback,
            userInfo: userInfo
        )
        if createdTap == nil {
            listenOnly = true
            createdTap = CGEvent.tapCreate(
                tap: .cgSessionEventTap,
                place: .headInsertEventTap,
                options: .listenOnly,
                eventsOfInterest: mask,
                callback: hotkeyEventTapCallback,
                userInfo: userInfo
            )
        }

        guard let tap = createdTap,
              let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0) else {
            return false
        }

        withLock {
            eventTap = tap
            runLoopSource = source
            isListenOnly = listenOnly
        }

        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        return true
    }

    public func stop() {
        let removed: (CFMachPort?, CFRunLoopSource?) = withLock {
            let current = (eventTap, runLoopSource)
            eventTap = nil
            runLoopSource = nil
            machine.setMode(.idle)
            return current
        }

        if let tap = removed.0 {
            CGEvent.tapEnable(tap: tap, enable: false)
            CFMachPortInvalidate(tap)
        }
        if let source = removed.1 {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
        }
    }

    public func syncMode(_ mode: HotkeySessionMode) {
        withLock {
            machine.setMode(mode)
        }
    }

    fileprivate func handleTapEvent(
        type: CGEventType,
        event: CGEvent
    ) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let tap = withLock({ eventTap }) {
                CGEvent.tapEnable(tap: tap, enable: true)
            }
            return Unmanaged.passUnretained(event)
        }

        let timestamp = ProcessInfo.processInfo.systemUptime
        guard let keyCode = UInt16(exactly: event.getIntegerValueField(.keyboardEventKeycode)) else {
            return Unmanaged.passUnretained(event)
        }

        let hotkeyEvent: HotkeyEvent?
        switch type {
        case .flagsChanged:
            if keyCode == HotkeyStateMachine.rightOptionKeyCode {
                let isPressed = Self.isRightOptionPressed(flags: event.flags)
                if isPressed {
                    let otherMask: UInt64 = CGEventFlags.maskCommand.rawValue
                        | CGEventFlags.maskShift.rawValue
                        | CGEventFlags.maskControl.rawValue
                        | Self.leftOptionDeviceMask
                    let hasOtherModifiersHeld = (event.flags.rawValue & otherMask) != 0
                    hotkeyEvent = .rightOptionDown(
                        timestamp: timestamp,
                        hasOtherModifiersHeld: hasOtherModifiersHeld
                    )
                } else {
                    hotkeyEvent = .rightOptionUp(timestamp: timestamp)
                }
            } else {
                hotkeyEvent = .otherModifierChanged(keyCode: keyCode, timestamp: timestamp)
            }
        case .keyDown:
            hotkeyEvent = .keyDown(keyCode: keyCode, timestamp: timestamp)
        default:
            hotkeyEvent = nil
        }

        guard let hotkeyEvent else {
            return Unmanaged.passUnretained(event)
        }

        let (action, listenOnly) = withLock { () -> (HotkeyAction, Bool) in
            let nextAction = machine.handle(hotkeyEvent)
            return (nextAction, isListenOnly)
        }

        dispatchAction(action)

        // Consume Esc when cancelling an active recording so it does not dismiss dialogs in other apps.
        if action == .cancelRecording && !listenOnly {
            return nil
        }
        return Unmanaged.passUnretained(event)
    }

    private func dispatchAction(_ action: HotkeyAction) {
        switch action {
        case .none:
            return
        case .startPreRoll:
            onPreRollChange?(true)
            onAction(action)
        case .discardPreRoll:
            onPreRollChange?(false)
            onAction(action)
        case .startRecording, .stopRecording, .cancelRecording:
            onAction(action)
        }
    }

    private func withLock<T>(_ body: () -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        return body()
    }

    private static func isRightOptionPressed(flags: CGEventFlags) -> Bool {
        let raw = flags.rawValue
        if (raw & rightOptionDeviceMask) != 0 {
            return true
        }
        if (raw & leftOptionDeviceMask) != 0 {
            return false
        }
        return flags.contains(.maskAlternate)
    }
}

private func hotkeyEventTapCallback(
    proxy: CGEventTapProxy,
    type: CGEventType,
    event: CGEvent,
    userInfo: UnsafeMutableRawPointer?
) -> Unmanaged<CGEvent>? {
    guard let userInfo else {
        return Unmanaged.passUnretained(event)
    }
    let manager = Unmanaged<MacHotkeyManager>.fromOpaque(userInfo).takeUnretainedValue()
    return manager.handleTapEvent(type: type, event: event)
}
#endif
