import Foundation

public struct GistSyncConfiguration: Sendable, Equatable {
    public static let defaultAPIBaseURLString = "https://api.github.com"
    public static let defaultGistFileName = "flowmingo-dictionary.json"
    public static let defaultGistDescription = "Flowmingo Personal Dictionary (Cross-Platform Sync)"
    public static let defaultSyncIntervalSeconds: TimeInterval = 300

    public let token: String
    public let gistId: String?
    public let lastETag: String?
    public let apiBaseURLString: String
    public let gistFileName: String
    public let gistDescription: String
    public let timeoutSeconds: TimeInterval

    public init(
        token: String,
        gistId: String? = nil,
        lastETag: String? = nil,
        apiBaseURLString: String = GistSyncConfiguration.defaultAPIBaseURLString,
        gistFileName: String = GistSyncConfiguration.defaultGistFileName,
        gistDescription: String = GistSyncConfiguration.defaultGistDescription,
        timeoutSeconds: TimeInterval = 30
    ) {
        self.token = token
        self.gistId = gistId
        self.lastETag = lastETag
        self.apiBaseURLString = apiBaseURLString
        self.gistFileName = gistFileName
        self.gistDescription = gistDescription
        self.timeoutSeconds = timeoutSeconds
    }
}

public struct DictionaryMergeResult: Sendable, Equatable {
    public let mergedEntries: [DictionaryEntry]
    public let shouldPushToRemote: Bool
    public let hasRemoteChangesForLocal: Bool
    public let localChangedCount: Int

    public init(
        mergedEntries: [DictionaryEntry],
        shouldPushToRemote: Bool,
        hasRemoteChangesForLocal: Bool,
        localChangedCount: Int
    ) {
        self.mergedEntries = mergedEntries
        self.shouldPushToRemote = shouldPushToRemote
        self.hasRemoteChangesForLocal = hasRemoteChangesForLocal
        self.localChangedCount = localChangedCount
    }
}

public struct DictionarySyncResult: Sendable, Equatable {
    public let gistId: String
    public let eTag: String?
    public let activeEntryCount: Int
    public let totalEntryCount: Int
    public let didPullRemoteChanges: Bool
    public let didPushLocalChanges: Bool
    public let skippedDueToNotModified: Bool
    public let createdNewGist: Bool
    public let syncedAt: Date

    public init(
        gistId: String,
        eTag: String?,
        activeEntryCount: Int,
        totalEntryCount: Int,
        didPullRemoteChanges: Bool,
        didPushLocalChanges: Bool,
        skippedDueToNotModified: Bool,
        createdNewGist: Bool,
        syncedAt: Date
    ) {
        self.gistId = gistId
        self.eTag = eTag
        self.activeEntryCount = activeEntryCount
        self.totalEntryCount = totalEntryCount
        self.didPullRemoteChanges = didPullRemoteChanges
        self.didPushLocalChanges = didPushLocalChanges
        self.skippedDueToNotModified = skippedDueToNotModified
        self.createdNewGist = createdNewGist
        self.syncedAt = syncedAt
    }
}

public enum DictionarySyncErrorKind: String, Codable, Sendable, Equatable, CaseIterable {
    case missingToken
    case authInvalid
    case gistNotFound
    case rateLimited
    case networkOffline
    case timeout
    case serverError
    case invalidResponse
    case storageError
    case unknown

    public var isRetryable: Bool {
        switch self {
        case .rateLimited, .networkOffline, .timeout, .serverError, .unknown:
            return true
        case .missingToken, .authInvalid, .gistNotFound, .invalidResponse, .storageError:
            return false
        }
    }

    public var userFacingSummary: String {
        switch self {
        case .missingToken:
            return "尚未設定 GitHub Token，請先輸入含 gist 權限的 Personal Access Token。"
        case .authInvalid:
            return "GitHub Token 無效或未勾選 gist 權限，本機變更已安全保留。"
        case .gistNotFound:
            return "找不到指定的 Gist ID，請檢查 ID 或清空讓系統自動尋找／建立。"
        case .rateLimited:
            return "GitHub API 請求頻率受限，本機變更已保留並將於下個週期自動重試。"
        case .networkOffline:
            return "目前離線，本機變更已保留並將於恢復連線後自動同步。"
        case .timeout:
            return "同步連線逾時，本機變更已保留並將於下個週期自動重試。"
        case .serverError:
            return "GitHub 服務暫時異常，本機變更已保留並將於下個週期自動重試。"
        case .invalidResponse:
            return "遠端 Gist 內容格式異常，本機資料未受影響。"
        case .storageError:
            return "本機資料庫讀寫失敗，請稍後重試。"
        case .unknown:
            return "同步發生未知錯誤，本機變更已保留並將自動重試。"
        }
    }
}

public struct DictionarySyncError: Error, LocalizedError, Sendable, Equatable {
    public let kind: DictionarySyncErrorKind
    public let message: String
    public let httpStatusCode: Int?

    public init(kind: DictionarySyncErrorKind, message: String, httpStatusCode: Int? = nil) {
        self.kind = kind
        self.message = message
        self.httpStatusCode = httpStatusCode
    }

    public var errorDescription: String? {
        kind.userFacingSummary
    }
}
