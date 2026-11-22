#if os(macOS)
import FlowmingoCore
import Foundation
import Security

public enum KeychainStoreError: Error, LocalizedError, Sendable {
    case encodingFailed
    case unexpectedStatus(OSStatus)

    public var errorDescription: String? {
        switch self {
        case .encodingFailed:
            return "無法編碼 API Key 資料。"
        case .unexpectedStatus(let status):
            if let message = SecCopyErrorMessageString(status, nil) as String? {
                return "Keychain 存取失敗：\(message)"
            }
            return "Keychain 存取失敗（狀態碼：\(status)）。"
        }
    }
}

/// Secure macOS Keychain storage for the Gemini API Key and GitHub Gist sync token.
public struct KeychainStore: APIKeyProviding, Sendable {
    public static let defaultService = "com.flowmingo.macos"
    public static let defaultAPIKeyAccount = "gemini-api-key"
    public static let defaultGistTokenAccount = "github-gist-token"

    public let service: String
    public let account: String
    public let gistTokenAccount: String

    public init(
        service: String = KeychainStore.defaultService,
        account: String = KeychainStore.defaultAPIKeyAccount,
        gistTokenAccount: String = KeychainStore.defaultGistTokenAccount
    ) {
        self.service = service
        self.account = account
        self.gistTokenAccount = gistTokenAccount
    }

    public func currentAPIKey() async -> String? {
        try? loadAPIKey()
    }

    public func saveAPIKey(_ apiKey: String) throws {
        try saveSecret(apiKey, account: account)
    }

    public func loadAPIKey() throws -> String? {
        try loadSecret(account: account)
    }

    public func deleteAPIKey() throws {
        try deleteSecret(account: account)
    }

    public func currentGistToken() async -> String? {
        try? loadGistToken()
    }

    public func saveGistToken(_ token: String) throws {
        try saveSecret(token, account: gistTokenAccount)
    }

    public func loadGistToken() throws -> String? {
        try loadSecret(account: gistTokenAccount)
    }

    public func deleteGistToken() throws {
        try deleteSecret(account: gistTokenAccount)
    }

    private func saveSecret(_ secret: String, account targetAccount: String) throws {
        let trimmed = secret.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            try deleteSecret(account: targetAccount)
            return
        }
        guard let encoded = trimmed.data(using: .utf8) else {
            throw KeychainStoreError.encodingFailed
        }

        let query = baseQuery(account: targetAccount)
        let updateAttributes: [String: Any] = [
            kSecValueData as String: encoded
        ]
        let updateStatus = SecItemUpdate(query as CFDictionary, updateAttributes as CFDictionary)
        if updateStatus == errSecSuccess {
            return
        }
        if updateStatus != errSecItemNotFound {
            throw KeychainStoreError.unexpectedStatus(updateStatus)
        }

        var addQuery = query
        addQuery[kSecValueData as String] = encoded
        addQuery[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let addStatus = SecItemAdd(addQuery as CFDictionary, nil)
        guard addStatus == errSecSuccess else {
            throw KeychainStoreError.unexpectedStatus(addStatus)
        }
    }

    private func loadSecret(account targetAccount: String) throws -> String? {
        var query = baseQuery(account: targetAccount)
        query[kSecReturnData as String] = kCFBooleanTrue
        query[kSecMatchLimit as String] = kSecMatchLimitOne

        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        if status == errSecItemNotFound {
            return nil
        }
        guard status == errSecSuccess else {
            throw KeychainStoreError.unexpectedStatus(status)
        }
        guard let data = item as? Data else {
            return nil
        }
        return String(bytes: data, encoding: .utf8)
    }

    private func deleteSecret(account targetAccount: String) throws {
        let status = SecItemDelete(baseQuery(account: targetAccount) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else {
            throw KeychainStoreError.unexpectedStatus(status)
        }
    }

    private func baseQuery(account targetAccount: String) -> [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: targetAccount
        ]
    }
}
#endif
