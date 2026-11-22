import Foundation

public enum RecordingStatus: String, Codable, Sendable, CaseIterable {
    case recording
    case cancelledSaved
    case recordedPending
    case transcribing
    case retryingScheduled
    case failedActionRequired
    case completed
}

public enum AudioFormat: String, Codable, Sendable, CaseIterable {
    case caf
    case m4a
    case wav

    public var mimeType: String {
        switch self {
        case .caf:
            return "audio/x-caf"
        case .m4a:
            return "audio/mp4"
        case .wav:
            return "audio/wav"
        }
    }

    public var fileExtension: String {
        rawValue
    }
}

public enum TranscriptionErrorKind: String, Codable, Sendable, CaseIterable {
    case networkOffline
    case timeout
    case rateLimited
    case serverError
    case authInvalid
    case quotaExceeded
    case audioCorrupted
    case invalidResponse
    case unknown

    public var isRetryable: Bool {
        switch self {
        case .networkOffline, .timeout, .rateLimited, .serverError, .invalidResponse, .unknown:
            return true
        case .authInvalid, .quotaExceeded, .audioCorrupted:
            return false
        }
    }

    public var userFacingSummary: String {
        switch self {
        case .networkOffline:
            return "目前離線，已保存音檔並將於恢復連線後自動補送。"
        case .timeout:
            return "轉錄逾時，已保存音檔並排程自動重試。"
        case .rateLimited:
            return "請求頻率受限，已保存音檔並排程自動重試。"
        case .serverError:
            return "AI 服務暫時異常，已保存音檔並排程自動重試。"
        case .authInvalid:
            return "API Key 無效或已過期，請前往設定更新後重新送出。"
        case .quotaExceeded:
            return "API 額度不足，請檢查帳單與配額後重新送出。"
        case .audioCorrupted:
            return "音檔損毀或無有效內容，請檢查麥克風設定。"
        case .invalidResponse:
            return "回傳格式異常，已保存音檔並排程自動重試。"
        case .unknown:
            return "發生未知錯誤，已保存音檔並排程自動重試。"
        }
    }
}

public enum SyncStatus: String, Codable, Sendable, CaseIterable {
    case localOnly
    case pendingUpload
    case synced
}

public enum AudioDeletionMode: Sendable, Equatable {
    case deleteRecordAndAudio
    case deleteAudioOnly
}

public struct RecordingRecord: Identifiable, Codable, Sendable, Equatable {
    public var id: UUID
    public var createdAt: Date
    public var updatedAt: Date
    public var status: RecordingStatus
    public var audioRelativePath: String?
    public var audioFormat: AudioFormat?
    public var audioSizeBytes: Int64
    public var durationSeconds: Double
    public var rawTranscript: String?
    public var polishedText: String?
    public var detectedLanguages: [String]
    public var errorKind: TranscriptionErrorKind?
    public var errorMessage: String?
    public var retryCount: Int
    public var nextRetryAt: Date?
    public var micDeviceName: String?
    public var targetAppBundleId: String?
    public var providerId: String?
    public var latencyMs: Int?
    public var syncStatus: SyncStatus

    public init(
        id: UUID = UUID(),
        createdAt: Date = Date(),
        updatedAt: Date = Date(),
        status: RecordingStatus = .recording,
        audioRelativePath: String? = nil,
        audioFormat: AudioFormat? = nil,
        audioSizeBytes: Int64 = 0,
        durationSeconds: Double = 0,
        rawTranscript: String? = nil,
        polishedText: String? = nil,
        detectedLanguages: [String] = [],
        errorKind: TranscriptionErrorKind? = nil,
        errorMessage: String? = nil,
        retryCount: Int = 0,
        nextRetryAt: Date? = nil,
        micDeviceName: String? = nil,
        targetAppBundleId: String? = nil,
        providerId: String? = nil,
        latencyMs: Int? = nil,
        syncStatus: SyncStatus = .localOnly
    ) {
        self.id = id
        self.createdAt = createdAt
        self.updatedAt = updatedAt
        self.status = status
        self.audioRelativePath = audioRelativePath
        self.audioFormat = audioFormat
        self.audioSizeBytes = audioSizeBytes
        self.durationSeconds = durationSeconds
        self.rawTranscript = rawTranscript
        self.polishedText = polishedText
        self.detectedLanguages = detectedLanguages
        self.errorKind = errorKind
        self.errorMessage = errorMessage
        self.retryCount = retryCount
        self.nextRetryAt = nextRetryAt
        self.micDeviceName = micDeviceName
        self.targetAppBundleId = targetAppBundleId
        self.providerId = providerId
        self.latencyMs = latencyMs
        self.syncStatus = syncStatus
    }
}

public struct DictionaryEntry: Identifiable, Codable, Sendable, Equatable {
    public var id: UUID
    public var term: String
    public var hints: [String]
    public var note: String?
    public var enabled: Bool
    public var createdAt: Date
    public var updatedAt: Date
    public var deletedAt: Date?
    public var syncStatus: SyncStatus

    public init(
        id: UUID = UUID(),
        term: String,
        hints: [String] = [],
        note: String? = nil,
        enabled: Bool = true,
        createdAt: Date = Date(),
        updatedAt: Date = Date(),
        deletedAt: Date? = nil,
        syncStatus: SyncStatus = .localOnly
    ) {
        self.id = id
        self.term = term
        self.hints = hints
        self.note = note
        self.enabled = enabled
        self.createdAt = createdAt
        self.updatedAt = updatedAt
        self.deletedAt = deletedAt
        self.syncStatus = syncStatus
    }
}

public struct TranscriptionResult: Codable, Sendable, Equatable {
    public let rawTranscript: String
    public let polishedText: String
    public let detectedLanguages: [String]
    public let providerId: String
    public let latencyMs: Int

    public init(
        rawTranscript: String,
        polishedText: String,
        detectedLanguages: [String],
        providerId: String,
        latencyMs: Int
    ) {
        self.rawTranscript = rawTranscript
        self.polishedText = polishedText
        self.detectedLanguages = detectedLanguages
        self.providerId = providerId
        self.latencyMs = latencyMs
    }
}

public struct TranscriptionError: Error, Sendable, Equatable {
    public let kind: TranscriptionErrorKind
    public let message: String
    public let httpStatusCode: Int?

    public init(kind: TranscriptionErrorKind, message: String, httpStatusCode: Int? = nil) {
        self.kind = kind
        self.message = message
        self.httpStatusCode = httpStatusCode
    }
}

public enum JSONValue: Codable, Sendable, Equatable {
    case string(String)
    case number(Double)
    case bool(Bool)
    case object([String: JSONValue])
    case array([JSONValue])
    case null

    public init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() {
            self = .null
        } else if let boolValue = try? container.decode(Bool.self) {
            self = .bool(boolValue)
        } else if let numberValue = try? container.decode(Double.self) {
            self = .number(numberValue)
        } else if let stringValue = try? container.decode(String.self) {
            self = .string(stringValue)
        } else if let arrayValue = try? container.decode([JSONValue].self) {
            self = .array(arrayValue)
        } else if let objectValue = try? container.decode([String: JSONValue].self) {
            self = .object(objectValue)
        } else {
            throw DecodingError.dataCorruptedError(in: container, debugDescription: "Unsupported JSON value")
        }
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .string(let value):
            try container.encode(value)
        case .number(let value):
            try container.encode(value)
        case .bool(let value):
            try container.encode(value)
        case .object(let value):
            try container.encode(value)
        case .array(let value):
            try container.encode(value)
        case .null:
            try container.encodeNil()
        }
    }
}
