using Flowmingo.Core.Models;
using Flowmingo.Core.Sync;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class DictionarySyncMergerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Merge_SameId_NewerUpdatedAtMillisecondWins_InBothDirections()
    {
        Guid id = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var older = new DictionaryEntry
        {
            Id = id,
            Term = "Flowmingo",
            Hints = ["佛羅明哥"],
            Note = "old note",
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime.AddMilliseconds(100),
            SyncStatus = SyncStatus.Synced,
        };
        var newer = older with
        {
            Term = "Flowmingo",
            Hints = ["佛羅明哥", "flow mingo"],
            Note = "new note",
            UpdatedAt = BaseTime.AddMilliseconds(101),
            SyncStatus = SyncStatus.PendingUpload,
        };

        // Local newer wins -> should push to remote.
        DictionaryMergeResult localWins = DictionarySyncMerger.Merge([newer], [older]);
        Assert.True(localWins.ShouldPushToRemote);
        DictionaryEntry merged1 = Assert.Single(localWins.MergedEntries);
        Assert.Equal("new note", merged1.Note);
        Assert.Equal(["佛羅明哥", "flow mingo"], merged1.Hints);
        Assert.Equal(SyncStatus.Synced, merged1.SyncStatus);

        // Remote newer wins -> remote already matches merged, so ShouldPushToRemote MUST be false.
        DictionaryMergeResult remoteWins = DictionarySyncMerger.Merge([older], [newer]);
        Assert.False(remoteWins.ShouldPushToRemote);
        DictionaryEntry merged2 = Assert.Single(remoteWins.MergedEntries);
        Assert.Equal("new note", merged2.Note);
        Assert.Equal(["佛羅明哥", "flow mingo"], merged2.Hints);
    }

    [Fact]
    public void Merge_SameId_TombstonePropagatesAndNeverResurrects()
    {
        Guid id = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var activeOld = new DictionaryEntry
        {
            Id = id,
            Term = "WASAPI",
            Hints = ["瓦薩比"],
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime.AddSeconds(10),
            DeletedAt = null,
            SyncStatus = SyncStatus.Synced,
        };
        var deletedNew = activeOld with
        {
            Enabled = false,
            UpdatedAt = BaseTime.AddSeconds(20),
            DeletedAt = BaseTime.AddSeconds(20),
            SyncStatus = SyncStatus.PendingUpload,
        };

        // Local deleted -> must push tombstone to remote.
        DictionaryMergeResult localDeleted = DictionarySyncMerger.Merge([deletedNew], [activeOld]);
        Assert.True(localDeleted.ShouldPushToRemote);
        Assert.Equal(0, localDeleted.ActiveEntryCount);
        Assert.Equal(1, localDeleted.TombstoneCount);
        DictionaryEntry tombstone1 = Assert.Single(localDeleted.MergedEntries);
        Assert.NotNull(tombstone1.DeletedAt);
        Assert.False(tombstone1.Enabled);

        // Remote deleted -> Device B pulls tombstone, 0 PATCH needed.
        DictionaryMergeResult remoteDeleted = DictionarySyncMerger.Merge([activeOld], [deletedNew]);
        Assert.False(remoteDeleted.ShouldPushToRemote);
        Assert.Equal(0, remoteDeleted.ActiveEntryCount);
        Assert.Equal(1, remoteDeleted.TombstoneCount);
        DictionaryEntry tombstone2 = Assert.Single(remoteDeleted.MergedEntries);
        Assert.NotNull(tombstone2.DeletedAt);
        Assert.False(tombstone2.Enabled);
    }

    [Fact]
    public void Merge_ExactMillisecondTie_PrefersTombstoneAndIsDeterministicAcrossArgumentOrder()
    {
        Guid id1 = Guid.Parse("33333333-3333-3333-3333-333333333333");
        DateTimeOffset exactTime = BaseTime.AddMilliseconds(555);
        var active = new DictionaryEntry
        {
            Id = id1,
            Term = "GRDB",
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = exactTime,
            DeletedAt = null,
        };
        var tombstone = active with
        {
            Enabled = false,
            DeletedAt = exactTime,
        };

        DictionaryMergeResult forward = DictionarySyncMerger.Merge([active], [tombstone]);
        DictionaryMergeResult reverse = DictionarySyncMerger.Merge([tombstone], [active]);

        Assert.NotNull(Assert.Single(forward.MergedEntries).DeletedAt);
        Assert.NotNull(Assert.Single(reverse.MergedEntries).DeletedAt);
        Assert.False(forward.ShouldPushToRemote);
        Assert.True(reverse.ShouldPushToRemote);

        // Exact tie between two active variants of the same ID must produce identical output regardless of order.
        Guid id2 = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var variantA = new DictionaryEntry
        {
            Id = id2,
            Term = "Alpha",
            Hints = ["a1"],
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = exactTime,
        };
        var variantB = new DictionaryEntry
        {
            Id = id2,
            Term = "Beta",
            Hints = ["b1", "b2"],
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = exactTime,
        };

        DictionaryMergeResult ab = DictionarySyncMerger.Merge([variantA], [variantB]);
        DictionaryMergeResult ba = DictionarySyncMerger.Merge([variantB], [variantA]);
        Assert.Equal(ab.MergedEntries[0].Term, ba.MergedEntries[0].Term);
        Assert.Equal(ab.MergedEntries[0].Hints, ba.MergedEntries[0].Hints);
    }

    [Fact]
    public void Merge_CrossDeviceDuplicateActiveTerm_ReconcilesWithHintsUnionAndTombstonesLoser()
    {
        Guid localId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid remoteId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        var localEntry = new DictionaryEntry
        {
            Id = localId,
            Term = "  Flowmingo  ",
            Hints = ["佛羅明哥", "Flow Mingo"],
            Note = "Windows note",
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime.AddMinutes(2),
            SyncStatus = SyncStatus.PendingUpload,
        };
        var remoteEntry = new DictionaryEntry
        {
            Id = remoteId,
            Term = "flowmingo",
            Hints = ["flow mingo", "紅鶴", "佛羅明哥"],
            Note = "macOS note",
            Enabled = true,
            CreatedAt = BaseTime.AddMinutes(-1),
            UpdatedAt = BaseTime.AddMinutes(1),
            SyncStatus = SyncStatus.Synced,
        };

        DictionaryMergeResult result = DictionarySyncMerger.Merge([localEntry], [remoteEntry]);

        Assert.True(result.ShouldPushToRemote);
        Assert.Equal(1, result.ActiveEntryCount);
        Assert.Equal(1, result.TombstoneCount);
        Assert.Equal(2, result.MergedEntries.Count);

        DictionaryEntry winner = Assert.Single(result.MergedEntries, e => e.DeletedAt is null);
        Assert.Equal(localId, winner.Id);
        Assert.Equal("Flowmingo", winner.Term);
        Assert.Equal("Windows note", winner.Note);
        Assert.True(winner.Enabled);
        // Case-insensitive union preserving winner's casing first, then unique hints from loser.
        Assert.Equal(["佛羅明哥", "Flow Mingo", "紅鶴"], winner.Hints);

        DictionaryEntry loser = Assert.Single(result.MergedEntries, e => e.DeletedAt is not null);
        Assert.Equal(remoteId, loser.Id);
        Assert.False(loser.Enabled);
        Assert.Equal(localEntry.UpdatedAt.ToUnixTimeMilliseconds(), loser.DeletedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(localEntry.UpdatedAt.ToUnixTimeMilliseconds(), loser.UpdatedAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Merge_IdenticalSemanticStateIgnoringSyncStatus_DoesNotPushToRemote()
    {
        Guid id = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var local = new DictionaryEntry
        {
            Id = id,
            Term = "Kubernetes",
            Hints = ["K8s", "庫伯內特斯"],
            Note = "Orchestration",
            Enabled = true,
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime.AddSeconds(30),
            SyncStatus = SyncStatus.PendingUpload,
        };
        var remote = local with { SyncStatus = SyncStatus.Synced };

        DictionaryMergeResult result = DictionarySyncMerger.Merge([local], [remote]);

        Assert.False(result.ShouldPushToRemote);
        Assert.Equal(1, result.ActiveEntryCount);
        Assert.Equal(0, result.TombstoneCount);
        Assert.Equal(SyncStatus.Synced, Assert.Single(result.MergedEntries).SyncStatus);

        // Idempotency check.
        DictionaryMergeResult secondPass = DictionarySyncMerger.Merge(result.MergedEntries, result.MergedEntries);
        Assert.False(secondPass.ShouldPushToRemote);
    }

    [Fact]
    public void Merge_DisjointLocalAndRemoteEntries_CombinesBothAndRequestsPush()
    {
        var localOnly = new DictionaryEntry
        {
            Id = Guid.Parse("66666666-6666-6666-6666-666666666666"),
            Term = "NAudio",
            Hints = ["N Audio"],
            CreatedAt = BaseTime,
            UpdatedAt = BaseTime,
            SyncStatus = SyncStatus.PendingUpload,
        };
        var remoteOnly = new DictionaryEntry
        {
            Id = Guid.Parse("77777777-7777-7777-7777-777777777777"),
            Term = "SwiftUI",
            Hints = ["Swift U I"],
            CreatedAt = BaseTime.AddSeconds(5),
            UpdatedAt = BaseTime.AddSeconds(5),
            SyncStatus = SyncStatus.Synced,
        };

        DictionaryMergeResult result = DictionarySyncMerger.Merge([localOnly], [remoteOnly]);

        Assert.True(result.ShouldPushToRemote);
        Assert.Equal(2, result.ActiveEntryCount);
        Assert.Equal(0, result.TombstoneCount);
        Assert.Contains(result.MergedEntries, e => e.Id == localOnly.Id);
        Assert.Contains(result.MergedEntries, e => e.Id == remoteOnly.Id);
    }
}
