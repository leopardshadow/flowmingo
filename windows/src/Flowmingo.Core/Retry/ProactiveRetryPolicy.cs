using Flowmingo.Core.Models;
using Flowmingo.Core.Storage;

namespace Flowmingo.Core.Retry;

public enum NetworkConnectivity
{
    Online,
    Offline,
}

public sealed record RetryDecision(
    RecordingStatus NextStatus,
    double? DelaySeconds,
    DateTimeOffset? NextRetryAt);

/// <summary>
/// Exponential backoff policy ([2, 5, 15, 30, 60] seconds), auto-retry cap, and error retry classification.
/// </summary>
public sealed class ProactiveRetryPolicy
{
    public static IReadOnlyList<double> DefaultBackoffSchedule { get; } = [2.0, 5.0, 15.0, 30.0, 60.0];
    public const int DefaultMaxAutoRetries = 3;

    public ProactiveRetryPolicy(
        IReadOnlyList<double>? backoffSchedule = null,
        int? maxAutoRetries = DefaultMaxAutoRetries)
    {
        BackoffSchedule = backoffSchedule is { Count: > 0 } ? backoffSchedule : DefaultBackoffSchedule;
        MaxAutoRetries = maxAutoRetries;
    }

    public IReadOnlyList<double> BackoffSchedule { get; }
    public int? MaxAutoRetries { get; }

    public double GetDelaySeconds(int retryCount)
    {
        int clampedIndex = Math.Clamp(retryCount, 0, BackoffSchedule.Count - 1);
        return BackoffSchedule[clampedIndex];
    }

    public static bool IsRetryable(TranscriptionErrorKind kind) => kind.IsRetryable();

    public RetryDecision Decide(
        TranscriptionErrorKind errorKind,
        int currentRetryCount,
        DateTimeOffset now)
    {
        if (!IsRetryable(errorKind))
        {
            return new RetryDecision(
                NextStatus: RecordingStatus.FailedActionRequired,
                DelaySeconds: null,
                NextRetryAt: null);
        }

        if (MaxAutoRetries is int maxRetries && currentRetryCount >= maxRetries)
        {
            return new RetryDecision(
                NextStatus: RecordingStatus.FailedActionRequired,
                DelaySeconds: null,
                NextRetryAt: null);
        }

        double delaySeconds = GetDelaySeconds(currentRetryCount);
        return new RetryDecision(
            NextStatus: RecordingStatus.RetryingScheduled,
            DelaySeconds: delaySeconds,
            NextRetryAt: now.AddSeconds(delaySeconds));
    }
}

/// <summary>
/// Schedules due retries and immediately wakes all retryingScheduled records on offline -> online transitions.
/// </summary>
public sealed class ProactiveRetryScheduler : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IRecordingVault _vault;
    private readonly Func<Guid, CancellationToken, Task> _onRetryRecord;

    public ProactiveRetryScheduler(
        IRecordingVault vault,
        Func<Guid, CancellationToken, Task> onRetryRecord,
        NetworkConnectivity initialConnectivity = NetworkConnectivity.Online,
        ProactiveRetryPolicy? policy = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _onRetryRecord = onRetryRecord ?? throw new ArgumentNullException(nameof(onRetryRecord));
        Connectivity = initialConnectivity;
        Policy = policy ?? new ProactiveRetryPolicy();
    }

    public NetworkConnectivity Connectivity { get; private set; }
    public ProactiveRetryPolicy Policy { get; }

    public async Task<IReadOnlyList<Guid>> UpdateConnectivityAsync(
        NetworkConnectivity newConnectivity,
        CancellationToken cancellationToken = default)
    {
        List<Guid> wokenIds = [];
        await _gate.WaitAsync(cancellationToken);
        try
        {
            NetworkConnectivity previous = Connectivity;
            Connectivity = newConnectivity;
            if (previous != NetworkConnectivity.Offline || newConnectivity != NetworkConnectivity.Online)
            {
                return wokenIds;
            }

            IReadOnlyList<RecordingRecord> retryable = await _vault.GetRetryableRecordingsAsync(cancellationToken);
            wokenIds.AddRange(retryable.Select(r => r.Id));
        }
        finally
        {
            _gate.Release();
        }

        foreach (Guid id in wokenIds)
        {
            await _onRetryRecord(id, cancellationToken);
        }

        return wokenIds;
    }

    public async Task<IReadOnlyList<Guid>> GetDueRecordIdsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Connectivity != NetworkConnectivity.Online)
            {
                return Array.Empty<Guid>();
            }

            IReadOnlyList<RecordingRecord> retryable = await _vault.GetRetryableRecordingsAsync(cancellationToken);
            return retryable
                .Where(r => !r.NextRetryAt.HasValue || r.NextRetryAt.Value <= now)
                .Select(r => r.Id)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<Guid>> ProcessDueRetriesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Guid> dueIds = await GetDueRecordIdsAsync(now, cancellationToken);
        foreach (Guid id in dueIds)
        {
            await _onRetryRecord(id, cancellationToken);
        }

        return dueIds;
    }

    public void Dispose() => _gate.Dispose();
}
