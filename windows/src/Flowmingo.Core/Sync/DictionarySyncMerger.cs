using Flowmingo.Core.Models;

namespace Flowmingo.Core.Sync;

/// <summary>
/// Deterministic Last-Write-Wins (LWW) millisecond-precision merger for cross-platform personal dictionary sync.
/// Strictly mirrors shared-spec/dictionary-sync.md Section 3 across macOS, Windows, and Android.
/// </summary>
public static class DictionarySyncMerger
{
    public static DictionaryMergeResult Merge(
        IReadOnlyList<DictionaryEntry> localEntries,
        IReadOnlyList<DictionaryEntry> remoteEntries)
    {
        ArgumentNullException.ThrowIfNull(localEntries);
        ArgumentNullException.ThrowIfNull(remoteEntries);

        Dictionary<Guid, DictionaryEntry> localById = IndexById(localEntries, out _);
        Dictionary<Guid, DictionaryEntry> remoteById = IndexById(remoteEntries, out bool remoteHadDuplicateIds);

        // Step 1: Merge by UUID (case-insensitive Guid) using deterministic LWW millisecond precedence.
        Dictionary<Guid, DictionaryEntry> mergedById = new(localById.Count + remoteById.Count);
        foreach (KeyValuePair<Guid, DictionaryEntry> pair in localById)
        {
            mergedById[pair.Key] = pair.Value;
        }

        foreach (KeyValuePair<Guid, DictionaryEntry> pair in remoteById)
        {
            mergedById[pair.Key] = mergedById.TryGetValue(pair.Key, out DictionaryEntry? existing)
                ? PickWinner(existing, pair.Value)
                : pair.Value;
        }

        // Step 2: Reconcile cross-device duplicate active terms (different IDs with identical normalized term).
        Dictionary<string, List<DictionaryEntry>> activeGroupsByTerm = new(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in mergedById.Values)
        {
            if (entry.DeletedAt.HasValue)
            {
                continue;
            }

            string normalizedTerm = entry.Term.Trim();
            if (normalizedTerm.Length == 0)
            {
                continue;
            }

            if (!activeGroupsByTerm.TryGetValue(normalizedTerm, out List<DictionaryEntry>? group))
            {
                group = [];
                activeGroupsByTerm[normalizedTerm] = group;
            }

            group.Add(entry);
        }

        foreach (List<DictionaryEntry> group in activeGroupsByTerm.Values)
        {
            if (group.Count <= 1)
            {
                continue;
            }

            group.Sort(CompareWinnerFirst);
            DictionaryEntry winner = group[0];

            List<string> unionHints = [];
            HashSet<string> seenHints = new(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry candidate in group)
            {
                foreach (string hint in candidate.Hints)
                {
                    if (seenHints.Add(hint))
                    {
                        unionHints.Add(hint);
                    }
                }
            }

            mergedById[winner.Id] = winner with
            {
                Hints = unionHints,
            };

            for (int i = 1; i < group.Count; i++)
            {
                DictionaryEntry loser = group[i];
                mergedById[loser.Id] = loser with
                {
                    Enabled = false,
                    DeletedAt = winner.UpdatedAt,
                    UpdatedAt = winner.UpdatedAt,
                };
            }
        }

        // Step 3: Canonical ordering and synced state projection.
        List<DictionaryEntry> canonical = mergedById.Values
            .Select(e => e with { SyncStatus = SyncStatus.Synced })
            .OrderBy(e => e.CreatedAt.ToUnixTimeMilliseconds())
            .ThenBy(e => e.Id.ToString("D"), StringComparer.Ordinal)
            .ToList();

        // Step 4: Determine whether remote needs a PATCH (semantic diff ignoring syncStatus).
        bool shouldPushToRemote = remoteHadDuplicateIds || !AreSemanticallyEquivalent(canonical, remoteById);

        // Step 5: Count local writes required to align SQLite with converged state.
        int localChangesApplied = 0;
        int activeCount = 0;
        int tombstoneCount = 0;

        foreach (DictionaryEntry entry in canonical)
        {
            if (entry.DeletedAt.HasValue)
            {
                tombstoneCount++;
            }
            else
            {
                activeCount++;
            }

            if (!localById.TryGetValue(entry.Id, out DictionaryEntry? localEntry)
                || !AreSemanticallyEqual(entry, localEntry)
                || localEntry.SyncStatus != SyncStatus.Synced)
            {
                localChangesApplied++;
            }
        }

        return new DictionaryMergeResult(
            MergedEntries: canonical,
            ShouldPushToRemote: shouldPushToRemote,
            LocalChangesApplied: localChangesApplied,
            ActiveEntryCount: activeCount,
            TombstoneCount: tombstoneCount);
    }

    private static Dictionary<Guid, DictionaryEntry> IndexById(
        IReadOnlyList<DictionaryEntry> entries,
        out bool hadDuplicateIds)
    {
        hadDuplicateIds = false;
        Dictionary<Guid, DictionaryEntry> map = new(entries.Count);
        foreach (DictionaryEntry raw in entries)
        {
            DictionaryEntry normalized = NormalizeEntry(raw);
            if (map.TryGetValue(normalized.Id, out DictionaryEntry? existing))
            {
                hadDuplicateIds = true;
                map[normalized.Id] = PickWinner(existing, normalized);
            }
            else
            {
                map[normalized.Id] = normalized;
            }
        }

        return map;
    }

    private static DictionaryEntry NormalizeEntry(DictionaryEntry entry)
    {
        DateTimeOffset createdUtc = TruncateToMillisecondsUtc(entry.CreatedAt);
        DateTimeOffset updatedUtc = TruncateToMillisecondsUtc(entry.UpdatedAt);
        DateTimeOffset? deletedUtc = entry.DeletedAt.HasValue
            ? TruncateToMillisecondsUtc(entry.DeletedAt.Value)
            : null;

        return entry with
        {
            Term = (entry.Term ?? string.Empty).Trim(),
            Hints = SanitizeHints(entry.Hints),
            Note = NormalizeNullable(entry.Note),
            Enabled = !deletedUtc.HasValue && entry.Enabled,
            CreatedAt = createdUtc,
            UpdatedAt = updatedUtc,
            DeletedAt = deletedUtc,
        };
    }

    private static IReadOnlyList<string> SanitizeHints(IReadOnlyList<string>? hints)
    {
        if (hints is null || hints.Count == 0)
        {
            return Array.Empty<string>();
        }

        List<string> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string hint in hints)
        {
            string trimmed = (hint ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static DictionaryEntry PickWinner(DictionaryEntry a, DictionaryEntry b) =>
        CompareWinnerFirst(a, b) <= 0 ? a : b;

    /// <summary>
    /// Strict total order where negative means <paramref name="a"/> wins over <paramref name="b"/>.
    /// </summary>
    private static int CompareWinnerFirst(DictionaryEntry a, DictionaryEntry b)
    {
        // 1. Newer updatedAt (millisecond precision) wins.
        int updatedCmp = b.UpdatedAt.ToUnixTimeMilliseconds().CompareTo(a.UpdatedAt.ToUnixTimeMilliseconds());
        if (updatedCmp != 0)
        {
            return updatedCmp;
        }

        // 2. Tie-breaker: tombstone (deletedAt != null) takes precedence over active entry.
        bool aDeleted = a.DeletedAt.HasValue;
        bool bDeleted = b.DeletedAt.HasValue;
        if (aDeleted != bDeleted)
        {
            return aDeleted ? -1 : 1;
        }

        if (aDeleted && bDeleted)
        {
            int deletedCmp = b.DeletedAt!.Value.ToUnixTimeMilliseconds()
                .CompareTo(a.DeletedAt!.Value.ToUnixTimeMilliseconds());
            if (deletedCmp != 0)
            {
                return deletedCmp;
            }
        }

        // 3. Lexicographical term order.
        int termCmp = string.CompareOrdinal(a.Term, b.Term);
        if (termCmp != 0)
        {
            return termCmp;
        }

        // 4. Enabled before disabled.
        if (a.Enabled != b.Enabled)
        {
            return a.Enabled ? -1 : 1;
        }

        // 5. More hints wins, then lexicographical hints join.
        int hintsCountCmp = b.Hints.Count.CompareTo(a.Hints.Count);
        if (hintsCountCmp != 0)
        {
            return hintsCountCmp;
        }

        int hintsJoinCmp = string.CompareOrdinal(string.Join('\0', a.Hints), string.Join('\0', b.Hints));
        if (hintsJoinCmp != 0)
        {
            return hintsJoinCmp;
        }

        // 6. Note, then UUID for strict total determinism.
        int noteCmp = string.CompareOrdinal(a.Note ?? string.Empty, b.Note ?? string.Empty);
        if (noteCmp != 0)
        {
            return noteCmp;
        }

        return string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D"));
    }

    private static bool AreSemanticallyEquivalent(
        List<DictionaryEntry> merged,
        Dictionary<Guid, DictionaryEntry> remoteById)
    {
        if (merged.Count != remoteById.Count)
        {
            return false;
        }

        foreach (DictionaryEntry entry in merged)
        {
            if (!remoteById.TryGetValue(entry.Id, out DictionaryEntry? remoteEntry)
                || !AreSemanticallyEqual(entry, remoteEntry))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreSemanticallyEqual(DictionaryEntry a, DictionaryEntry b)
    {
        if (a.Id != b.Id
            || !string.Equals(a.Term, b.Term, StringComparison.Ordinal)
            || a.Enabled != b.Enabled
            || !string.Equals(a.Note, b.Note, StringComparison.Ordinal)
            || a.CreatedAt.ToUnixTimeMilliseconds() != b.CreatedAt.ToUnixTimeMilliseconds()
            || a.UpdatedAt.ToUnixTimeMilliseconds() != b.UpdatedAt.ToUnixTimeMilliseconds()
            || a.DeletedAt?.ToUnixTimeMilliseconds() != b.DeletedAt?.ToUnixTimeMilliseconds()
            || a.Hints.Count != b.Hints.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Hints.Count; i++)
        {
            if (!string.Equals(a.Hints[i], b.Hints[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string? NormalizeNullable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static DateTimeOffset TruncateToMillisecondsUtc(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());
}
