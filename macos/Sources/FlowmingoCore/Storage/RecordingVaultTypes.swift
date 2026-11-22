import Foundation

public struct CrashRecoveryReport: Sendable, Equatable {
    public let rescuedRecordingIds: [UUID]
    public let corruptedRecordingIds: [UUID]
    public let orphanRecordingIds: [UUID]

    public init(
        rescuedRecordingIds: [UUID] = [],
        corruptedRecordingIds: [UUID] = [],
        orphanRecordingIds: [UUID] = []
    ) {
        self.rescuedRecordingIds = rescuedRecordingIds
        self.corruptedRecordingIds = corruptedRecordingIds
        self.orphanRecordingIds = orphanRecordingIds
    }
}

public struct VaultPragmaInfo: Sendable, Equatable {
    public let journalMode: String
    public let synchronous: Int

    public init(journalMode: String, synchronous: Int) {
        self.journalMode = journalMode
        self.synchronous = synchronous
    }
}

public enum VaultError: Error, Sendable, Equatable {
    case databaseOpenFailed(String)
    case statementFailed(String)
    case recordNotFound(UUID)
    case invalidAudioReplacement(String)
    case fileSystemError(String)
}

public protocol RecordingVaulting: Sendable {
    func audioFileURL(for relativePath: String) async -> URL
    func insertRecording(_ record: RecordingRecord) async throws
    func updateRecording(_ record: RecordingRecord) async throws
    func fetchRecording(id: UUID) async throws -> RecordingRecord?
    func fetchRecordings(
        status: RecordingStatus?,
        searchQuery: String?,
        limit: Int?
    ) async throws -> [RecordingRecord]
    func fetchRetryableRecordings() async throws -> [RecordingRecord]
    func deleteRecording(id: UUID, mode: AudioDeletionMode) async throws
    func swapAudioFile(
        recordingId: UUID,
        newRelativePath: String,
        newFormat: AudioFormat
    ) async throws -> RecordingRecord
    func performCrashRecovery(now: Date) async throws -> CrashRecoveryReport
    func upsertDictionaryEntry(_ entry: DictionaryEntry) async throws
    func fetchDictionaryEntry(id: UUID) async throws -> DictionaryEntry?
    func fetchDictionaryEntries(enabledOnly: Bool) async throws -> [DictionaryEntry]
    func fetchAllDictionaryEntriesIncludingDeleted() async throws -> [DictionaryEntry]
    func hasPendingDictionarySync() async throws -> Bool
    func deleteDictionaryEntry(id: UUID) async throws
}
