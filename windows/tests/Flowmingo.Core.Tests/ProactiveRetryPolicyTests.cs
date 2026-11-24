using Flowmingo.Core.Models;
using Flowmingo.Core.Retry;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class ProactiveRetryPolicyTests
{
    [Fact]
    public void GetDelaySeconds_FollowsBackoffScheduleAndClampsAtSixtySeconds()
    {
        var policy = new ProactiveRetryPolicy();

        Assert.Equal(2.0, policy.GetDelaySeconds(0));
        Assert.Equal(5.0, policy.GetDelaySeconds(1));
        Assert.Equal(15.0, policy.GetDelaySeconds(2));
        Assert.Equal(30.0, policy.GetDelaySeconds(3));
        Assert.Equal(60.0, policy.GetDelaySeconds(4));
        Assert.Equal(60.0, policy.GetDelaySeconds(5));
        Assert.Equal(60.0, policy.GetDelaySeconds(25));
        Assert.Equal(2.0, policy.GetDelaySeconds(-1));
    }

    [Theory]
    [InlineData(TranscriptionErrorKind.NetworkOffline, true)]
    [InlineData(TranscriptionErrorKind.Timeout, true)]
    [InlineData(TranscriptionErrorKind.RateLimited, true)]
    [InlineData(TranscriptionErrorKind.ServerError, true)]
    [InlineData(TranscriptionErrorKind.InvalidResponse, true)]
    [InlineData(TranscriptionErrorKind.Unknown, true)]
    [InlineData(TranscriptionErrorKind.AuthInvalid, false)]
    [InlineData(TranscriptionErrorKind.QuotaExceeded, false)]
    [InlineData(TranscriptionErrorKind.AudioCorrupted, false)]
    public void IsRetryable_MatchesSharedSpecClassification(TranscriptionErrorKind kind, bool expectedRetryable)
    {
        Assert.Equal(expectedRetryable, ProactiveRetryPolicy.IsRetryable(kind));
        Assert.Equal(expectedRetryable, kind.IsRetryable());
    }

    [Fact]
    public void Decide_SchedulesRetryForRetryableErrorsAndStopsForActionRequiredErrors()
    {
        var policy = new ProactiveRetryPolicy();
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        RetryDecision retryable = policy.Decide(TranscriptionErrorKind.RateLimited, currentRetryCount: 2, now);
        Assert.Equal(RecordingStatus.RetryingScheduled, retryable.NextStatus);
        Assert.Equal(15.0, retryable.DelaySeconds);
        Assert.Equal(now.AddSeconds(15), retryable.NextRetryAt);

        RetryDecision auth = policy.Decide(TranscriptionErrorKind.AuthInvalid, currentRetryCount: 0, now);
        Assert.Equal(RecordingStatus.FailedActionRequired, auth.NextStatus);
        Assert.Null(auth.DelaySeconds);
        Assert.Null(auth.NextRetryAt);

        RetryDecision quota = policy.Decide(TranscriptionErrorKind.QuotaExceeded, currentRetryCount: 0, now);
        Assert.Equal(RecordingStatus.FailedActionRequired, quota.NextStatus);
        Assert.Null(quota.NextRetryAt);

        RetryDecision corrupted = policy.Decide(TranscriptionErrorKind.AudioCorrupted, currentRetryCount: 0, now);
        Assert.Equal(RecordingStatus.FailedActionRequired, corrupted.NextStatus);
        Assert.Null(corrupted.NextRetryAt);

        RetryDecision capped = policy.Decide(TranscriptionErrorKind.ServerError, currentRetryCount: 3, now);
        Assert.Equal(RecordingStatus.FailedActionRequired, capped.NextStatus);
        Assert.Null(capped.DelaySeconds);
        Assert.Null(capped.NextRetryAt);
    }

    [Fact]
    public async Task ProactiveRetryScheduler_WakesAllRetryableItemsOnOfflineToOnlineTransition()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        var rec1 = new RecordingRecord
        {
            Status = RecordingStatus.RetryingScheduled,
            NextRetryAt = now.AddSeconds(60),
            CreatedAt = now.AddMinutes(-2),
            UpdatedAt = now.AddMinutes(-2),
        };
        var rec2 = new RecordingRecord
        {
            Status = RecordingStatus.RetryingScheduled,
            NextRetryAt = now.AddSeconds(30),
            CreatedAt = now.AddMinutes(-1),
            UpdatedAt = now.AddMinutes(-1),
        };
        var recFailed = new RecordingRecord
        {
            Status = RecordingStatus.FailedActionRequired,
            ErrorKind = TranscriptionErrorKind.AuthInvalid,
        };
        await vault.InsertRecordingAsync(rec1);
        await vault.InsertRecordingAsync(rec2);
        await vault.InsertRecordingAsync(recFailed);

        List<Guid> retried = [];
        using var scheduler = new ProactiveRetryScheduler(
            vault,
            (id, _) =>
            {
                retried.Add(id);
                return Task.CompletedTask;
            },
            initialConnectivity: NetworkConnectivity.Offline);

        // Staying offline does not wake anything.
        Assert.Empty(await scheduler.ProcessDueRetriesAsync(now.AddMinutes(5)));

        // Transition offline -> online immediately wakes all retryingScheduled items regardless of countdown.
        IReadOnlyList<Guid> woken = await scheduler.UpdateConnectivityAsync(NetworkConnectivity.Online);
        Assert.Equal([rec1.Id, rec2.Id], woken);
        Assert.Equal([rec1.Id, rec2.Id], retried);

        // Subsequent online -> online does not re-trigger wake.
        IReadOnlyList<Guid> redundant = await scheduler.UpdateConnectivityAsync(NetworkConnectivity.Online);
        Assert.Empty(redundant);
    }
}
