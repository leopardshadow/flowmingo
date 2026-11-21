import FlowmingoCore
import XCTest

final class HotkeyStateMachineTests: XCTestCase {
    func testRightOptionPureTapTogglesIdleToRecordingAndBack() {
        var machine = HotkeyStateMachine()
        XCTAssertEqual(machine.mode, .idle)

        let downStart = machine.handle(.rightOptionDown(timestamp: 10.0))
        XCTAssertEqual(downStart, .startPreRoll)
        XCTAssertEqual(machine.mode, .idle)

        let upStart = machine.handle(.rightOptionUp(timestamp: 10.18))
        XCTAssertEqual(upStart, .startRecording)
        XCTAssertEqual(machine.mode, .recording)

        let downStop = machine.handle(.rightOptionDown(timestamp: 14.0))
        XCTAssertEqual(downStop, .none)
        XCTAssertEqual(machine.mode, .recording)

        let upStop = machine.handle(.rightOptionUp(timestamp: 14.20))
        XCTAssertEqual(upStop, .stopRecording)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testLeftOptionIsCompletelyIgnored() {
        var machine = HotkeyStateMachine()

        let leftDown = machine.handleKeyEvent(
            keyCode: HotkeyStateMachine.leftOptionKeyCode,
            isModifier: true,
            isPressed: true,
            timestamp: 1.0
        )
        let leftUp = machine.handleKeyEvent(
            keyCode: HotkeyStateMachine.leftOptionKeyCode,
            isModifier: true,
            isPressed: false,
            timestamp: 1.12
        )

        XCTAssertEqual(leftDown, .none)
        XCTAssertEqual(leftUp, .none)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testRightOptionWithAnotherKeyRejectsComboAndDiscardsPreRoll() {
        var machine = HotkeyStateMachine()

        XCTAssertEqual(machine.handle(.rightOptionDown(timestamp: 2.0)), .startPreRoll)
        let comboInterrupt = machine.handle(.keyDown(keyCode: 8, timestamp: 2.08))
        XCTAssertEqual(comboInterrupt, .discardPreRoll)

        let release = machine.handle(.rightOptionUp(timestamp: 2.15))
        XCTAssertEqual(release, .none)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testRightOptionWithOtherModifierRejectsCombo() {
        var machine = HotkeyStateMachine()

        XCTAssertEqual(machine.handle(.rightOptionDown(timestamp: 5.0)), .startPreRoll)
        XCTAssertEqual(
            machine.handle(.otherModifierChanged(keyCode: 55, timestamp: 5.05)),
            .discardPreRoll
        )
        XCTAssertEqual(machine.handle(.rightOptionUp(timestamp: 5.12)), .none)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testRightOptionLongHoldExceeding450MsIsRejected() {
        var machine = HotkeyStateMachine(maxTapDuration: 0.45)

        XCTAssertEqual(machine.handle(.rightOptionDown(timestamp: 20.0)), .startPreRoll)
        let release = machine.handle(.rightOptionUp(timestamp: 20.46))
        XCTAssertEqual(release, .discardPreRoll)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testRightOptionAtExact450MsBoundaryIsAccepted() {
        var machine = HotkeyStateMachine(maxTapDuration: 0.45)

        XCTAssertEqual(machine.handle(.rightOptionDown(timestamp: 30.0)), .startPreRoll)
        let release = machine.handle(.rightOptionUp(timestamp: 30.45))
        XCTAssertEqual(release, .startRecording)
        XCTAssertEqual(machine.mode, .recording)
    }

    func testEscapeCancelsOnlyDuringRecording() {
        var machine = HotkeyStateMachine()

        let escWhileIdle = machine.handle(.keyDown(keyCode: HotkeyStateMachine.escapeKeyCode, timestamp: 1.0))
        XCTAssertEqual(escWhileIdle, .none)
        XCTAssertEqual(machine.mode, .idle)

        _ = machine.handle(.rightOptionDown(timestamp: 2.0))
        _ = machine.handle(.rightOptionUp(timestamp: 2.1))
        XCTAssertEqual(machine.mode, .recording)

        let escWhileRecording = machine.handle(.keyDown(keyCode: HotkeyStateMachine.escapeKeyCode, timestamp: 3.0))
        XCTAssertEqual(escWhileRecording, .cancelRecording)
        XCTAssertEqual(machine.mode, .idle)
    }

    func testHandleKeyEventMapsRightOptionAndEscapeCorrectly() {
        var machine = HotkeyStateMachine()

        XCTAssertEqual(
            machine.handleKeyEvent(
                keyCode: HotkeyStateMachine.rightOptionKeyCode,
                isModifier: true,
                isPressed: true,
                timestamp: 1.0
            ),
            .startPreRoll
        )
        XCTAssertEqual(
            machine.handleKeyEvent(
                keyCode: HotkeyStateMachine.rightOptionKeyCode,
                isModifier: true,
                isPressed: false,
                timestamp: 1.15
            ),
            .startRecording
        )
        XCTAssertEqual(
            machine.handleKeyEvent(
                keyCode: HotkeyStateMachine.escapeKeyCode,
                isModifier: false,
                isPressed: true,
                timestamp: 2.5
            ),
            .cancelRecording
        )
        XCTAssertEqual(machine.mode, .idle)
    }

    func testPreHeldOtherModifierRejectsRightOptionTap() {
        var machine = HotkeyStateMachine()

        let down = machine.handle(.rightOptionDown(timestamp: 10.0, hasOtherModifiersHeld: true))
        XCTAssertEqual(down, .none)

        let up = machine.handle(.rightOptionUp(timestamp: 10.12))
        XCTAssertEqual(up, .none)
        XCTAssertEqual(machine.mode, .idle)

        let downViaKeyEvent = machine.handleKeyEvent(
            keyCode: HotkeyStateMachine.rightOptionKeyCode,
            isModifier: true,
            isPressed: true,
            timestamp: 12.0,
            hasOtherModifiersHeld: true
        )
        let upViaKeyEvent = machine.handleKeyEvent(
            keyCode: HotkeyStateMachine.rightOptionKeyCode,
            isModifier: true,
            isPressed: false,
            timestamp: 12.10,
            hasOtherModifiersHeld: true
        )
        XCTAssertEqual(downViaKeyEvent, .none)
        XCTAssertEqual(upViaKeyEvent, .none)
        XCTAssertEqual(machine.mode, .idle)
    }
}
