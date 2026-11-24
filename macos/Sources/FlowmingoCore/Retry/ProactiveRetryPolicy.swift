import Foundation

public enum NetworkConnectivity: Sendable, Equatable {
    case online
    case offline
}

public struct RetryDecision: Sendable, Equatable {
    public let nextStatus: RecordingStatus
    public let delaySeconds: TimeInterval?
    public let nextRetryAt: Date?

    public init(nextStatus: RecordingStatus, delaySeconds: TimeInterval?, nextRetryAt: Date?) {
        self.nextStatus = nextStatus
        self.delaySeconds = delaySeconds
        self.nextRetryAt = nextRetryAt
    }
}

/// Exponential backoff policy ([2, 5, 15, 30, 60] seconds), auto-retry cap, and error retry classification.
public struct ProactiveRetryPolicy: Sendable {
    public static let defaultBackoffSchedule: [TimeInterval] = [2, 5, 15, 30, 60]
    public static let defaultMaxAutoRetries = 3

    public let backoffSchedule: [TimeInterval]
    public let maxAutoRetries: Int?

    public init(
        backoffSchedule: [TimeInterval] = ProactiveRetryPolicy.defaultBackoffSchedule,
        maxAutoRetries: Int? = ProactiveRetryPolicy.defaultMaxAutoRetries
    ) {
        self.backoffSchedule = backoffSchedule.isEmpty ? Self.defaultBackoffSchedule : backoffSchedule
        self.maxAutoRetries = maxAutoRetries
    }

    public func delay(forRetryCount retryCount: Int) -> TimeInterval {
        let clampedIndex = min(max(0, retryCount), backoffSchedule.count - 1)
        return backoffSchedule[clampedIndex]
    }

    public func isRetryable(_ kind: TranscriptionErrorKind) -> Bool {
        kind.isRetryable
    }

    public func decide(
        errorKind: TranscriptionErrorKind,
        currentRetryCount: Int,
        now: Date
    ) -> RetryDecision {
        guard isRetryable(errorKind) else {
            return RetryDecision(
                nextStatus: .failedActionRequired,
                delaySeconds: nil,
                nextRetryAt: nil
            )
        }

        if let maxAutoRetries, currentRetryCount >= maxAutoRetries {
            return RetryDecision(
                nextStatus: .failedActionRequired,
                delaySeconds: nil,
                nextRetryAt: nil
            )
        }

        let delaySeconds = delay(forRetryCount: currentRetryCount)
        return RetryDecision(
            nextStatus: .retryingScheduled,
            delaySeconds: delaySeconds,
            nextRetryAt: now.addingTimeInterval(delaySeconds)
        )
    }
}

/// Schedules due retries and immediately wakes all retryingScheduled records on offline -> online transitions.
public actor ProactiveRetryScheduler {
    public private(set) var connectivity: NetworkConnectivity
    public let policy: ProactiveRetryPolicy
    private let vault: RecordingVaulting
    private let onRetryRecord: @Sendable (UUID) async -> Void

    public init(
        initialConnectivity: NetworkConnectivity = .online,
        policy: ProactiveRetryPolicy = ProactiveRetryPolicy(),
        vault: RecordingVaulting,
        onRetryRecord: @escaping @Sendable (UUID) async -> Void
    ) {
        self.connectivity = initialConnectivity
        self.policy = policy
        self.vault = vault
        self.onRetryRecord = onRetryRecord
    }

    public func updateConnectivity(_ newConnectivity: NetworkConnectivity) async -> [UUID] {
        let previous = connectivity
        connectivity = newConnectivity

        guard previous == .offline && newConnectivity == .online else {
            return []
        }

        guard let retryable = try? await vault.fetchRetryableRecordings() else {
            return []
        }

        let wokenIds = retryable.map(\.id)
        for id in wokenIds {
            await onRetryRecord(id)
        }
        return wokenIds
    }

    public func dueRecordIDs(at now: Date) async throws -> [UUID] {
        guard connectivity == .online else {
            return []
        }
        let retryable = try await vault.fetchRetryableRecordings()
        return retryable.compactMap { record in
            guard let nextRetryAt = record.nextRetryAt else {
                return record.id
            }
            return nextRetryAt <= now ? record.id : nil
        }
    }

    public func processDueRetries(at now: Date) async -> [UUID] {
        guard let dueIds = try? await dueRecordIDs(at: now) else {
            return []
        }
        for id in dueIds {
            await onRetryRecord(id)
        }
        return dueIds
    }
}
