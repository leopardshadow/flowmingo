#if os(macOS)
import AppKit
import ApplicationServices
import FlowmingoCore
import Foundation

/// Detects whether macOS keyboard focus is currently inside an editable text input element
/// and reports the frontmost application's bundle identifier.
public struct MacFocusDetector: FocusDetecting, Sendable {
    private static let editableRoles: Set<String> = [
        kAXTextFieldRole,
        kAXTextAreaRole,
        kAXComboBoxRole
    ]

    public init() {}

    public func currentFocus() async -> FocusContext {
        let bundleId = await MainActor.run {
            NSWorkspace.shared.frontmostApplication?.bundleIdentifier
        }
        let isEditable = await Task.detached(priority: .userInitiated) {
            Self.isFocusedElementEditableTextInput()
        }.value
        return FocusContext(isTextInputFocused: isEditable, appBundleId: bundleId)
    }

    private static func isFocusedElementEditableTextInput() -> Bool {
        guard AXIsProcessTrusted() else {
            return false
        }

        let systemWide = AXUIElementCreateSystemWide()
        _ = AXUIElementSetMessagingTimeout(systemWide, 0.5)

        var focusedRef: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(
            systemWide,
            kAXFocusedUIElementAttribute as CFString,
            &focusedRef
        )
        guard status == .success,
              let ref = focusedRef,
              CFGetTypeID(ref) == AXUIElementGetTypeID() else {
            return false
        }

        let element = unsafeDowncast(ref, to: AXUIElement.self)
        _ = AXUIElementSetMessagingTimeout(element, 0.5)
        if let enabled = boolAttribute(element, attribute: kAXEnabledAttribute), !enabled {
            return false
        }

        if let role = stringAttribute(element, attribute: kAXRoleAttribute),
           editableRoles.contains(role) {
            return isAttributeSettable(element, attribute: kAXValueAttribute)
                || isAttributeSettable(element, attribute: kAXSelectedTextAttribute)
        }

        if let subrole = stringAttribute(element, attribute: kAXSubroleAttribute),
           subrole == kAXSearchFieldSubrole {
            return true
        }

        // Chromium, Electron, and WebKit contentEditable areas expose AXEditable = true.
        if let editable = boolAttribute(element, attribute: "AXEditable"), editable {
            return true
        }

        return isAttributeSettable(element, attribute: kAXSelectedTextAttribute)
    }

    private static func stringAttribute(_ element: AXUIElement, attribute: String) -> String? {
        var value: CFTypeRef?
        let result = AXUIElementCopyAttributeValue(element, attribute as CFString, &value)
        guard result == .success else {
            return nil
        }
        return value as? String
    }

    private static func boolAttribute(_ element: AXUIElement, attribute: String) -> Bool? {
        var value: CFTypeRef?
        let result = AXUIElementCopyAttributeValue(element, attribute as CFString, &value)
        guard result == .success, let number = value as? NSNumber else {
            return nil
        }
        return number.boolValue
    }

    private static func isAttributeSettable(_ element: AXUIElement, attribute: String) -> Bool {
        var settable = DarwinBoolean(false)
        let result = AXUIElementIsAttributeSettable(element, attribute as CFString, &settable)
        return result == .success && settable.boolValue
    }
}
#endif
