import Foundation

public enum HotkeySessionMode: Sendable, Equatable {
    case idle
    case recording
}

public enum HotkeyEvent: Sendable, Equatable {
    case rightOptionDown(timestamp: TimeInterval, hasOtherModifiersHeld: Bool = false)
    case rightOptionUp(timestamp: TimeInterval)
    case keyDown(keyCode: UInt16, timestamp: TimeInterval)
    case otherModifierChanged(keyCode: UInt16, timestamp: TimeInterval)
}

public enum HotkeyAction: Sendable, Equatable {
    case none
    case startPreRoll
    case discardPreRoll
    case startRecording
    case stopRecording
    case cancelRecording
}

/// Pure state machine for Right Option (keyCode 61) tap-to-toggle dictation and Esc cancellation.
public struct HotkeyStateMachine: Sendable {
    public static let rightOptionKeyCode: UInt16 = 61
    public static let leftOptionKeyCode: UInt16 = 58
    public static let escapeKeyCode: UInt16 = 53

    public let maxTapDuration: TimeInterval
    public private(set) var mode: HotkeySessionMode

    private var rightOptionPressTimestamp: TimeInterval?
    private var comboDetected = false
    private var preRollActive = false

    public init(maxTapDuration: TimeInterval = 0.45, initialMode: HotkeySessionMode = .idle) {
        self.maxTapDuration = maxTapDuration
        self.mode = initialMode
    }

    public mutating func setMode(_ mode: HotkeySessionMode) {
        self.mode = mode
        if mode == .idle {
            rightOptionPressTimestamp = nil
            comboDetected = false
            preRollActive = false
        }
    }

    public mutating func handle(_ event: HotkeyEvent) -> HotkeyAction {
        switch event {
        case .rightOptionDown(let timestamp, let hasOtherModifiersHeld):
            return handleRightOptionDown(at: timestamp, hasOtherModifiersHeld: hasOtherModifiersHeld)
        case .rightOptionUp(let timestamp):
            return handleRightOptionUp(at: timestamp)
        case .keyDown(let keyCode, _):
            return handleOtherKeyDown(keyCode: keyCode)
        case .otherModifierChanged:
            return handleOtherModifierChanged()
        }
    }

    public mutating func handleKeyEvent(
        keyCode: UInt16,
        isModifier: Bool,
        isPressed: Bool,
        timestamp: TimeInterval,
        hasOtherModifiersHeld: Bool = false
    ) -> HotkeyAction {
        if keyCode == Self.rightOptionKeyCode {
            return handle(
                isPressed
                    ? .rightOptionDown(timestamp: timestamp, hasOtherModifiersHeld: hasOtherModifiersHeld)
                    : .rightOptionUp(timestamp: timestamp)
            )
        }
        if isModifier {
            return handle(.otherModifierChanged(keyCode: keyCode, timestamp: timestamp))
        }
        if isPressed {
            return handle(.keyDown(keyCode: keyCode, timestamp: timestamp))
        }
        return .none
    }

    private mutating func handleRightOptionDown(
        at timestamp: TimeInterval,
        hasOtherModifiersHeld: Bool
    ) -> HotkeyAction {
        // Ignore repeated keyDown events while Right Option is already held.
        guard rightOptionPressTimestamp == nil else {
            return .none
        }
        rightOptionPressTimestamp = timestamp
        comboDetected = hasOtherModifiersHeld
        if hasOtherModifiersHeld {
            preRollActive = false
            return .none
        }
        if mode == .idle {
            preRollActive = true
            return .startPreRoll
        }
        return .none
    }

    private mutating func handleOtherKeyDown(keyCode: UInt16) -> HotkeyAction {
        if rightOptionPressTimestamp != nil {
            comboDetected = true
            if preRollActive {
                preRollActive = false
                return .discardPreRoll
            }
            return .none
        }

        if keyCode == Self.escapeKeyCode && mode == .recording {
            mode = .idle
            return .cancelRecording
        }
        return .none
    }

    private mutating func handleOtherModifierChanged() -> HotkeyAction {
        guard rightOptionPressTimestamp != nil else {
            return .none
        }
        comboDetected = true
        if preRollActive {
            preRollActive = false
            return .discardPreRoll
        }
        return .none
    }

    private mutating func handleRightOptionUp(at timestamp: TimeInterval) -> HotkeyAction {
        guard let pressTimestamp = rightOptionPressTimestamp else {
            return .none
        }
        rightOptionPressTimestamp = nil

        let holdDuration = timestamp - pressTimestamp
        let wasCombo = comboDetected
        let hadPreRoll = preRollActive
        comboDetected = false
        preRollActive = false

        // Allow tiny floating-point tolerance around maxTapDuration (e.g. 0.45s exact boundary).
        let isValidTap = !wasCombo && holdDuration >= 0 && holdDuration <= (maxTapDuration + 1e-6)
        guard isValidTap else {
            return hadPreRoll ? .discardPreRoll : .none
        }

        switch mode {
        case .idle:
            mode = .recording
            return .startRecording
        case .recording:
            mode = .idle
            return .stopRecording
        }
    }
}
