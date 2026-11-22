using Flowmingo.Core.Audio;
using Flowmingo.Core.Models;
using Flowmingo.Core.Storage;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class SqliteRecordingVaultTests
{
    [Fact]
    public async Task Vault_ConfiguresWalModeAndFullSynchronous()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();

        VaultPragmaInfo pragma = await vault.GetPragmaInfoAsync();
        Assert.Equal("wal", pragma.JournalMode, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, pragma.Synchronous);
    }

    [Fact]
    public async Task RecordingsCrud_SearchAndStatusFilter_PersistAllSchemaFields()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var t1 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        var rec1 = new RecordingRecord
        {
            CreatedAt = t1,
            UpdatedAt = t1,
            Status = RecordingStatus.Completed,
            AudioRelativePath = "r1.m4a",
            AudioFormat = AudioFormat.M4a,
            AudioSizeBytes = 1024,
            DurationSeconds = 4.2,
            RawTranscript = "呃 我用 Flowmingo 測試",
            PolishedText = "我使用 Flowmingo 測試。",
            DetectedLanguages = ["zh-TW", "en"],
            MicDeviceName = "USB Mic",
            TargetAppBundleId = "code.exe",
            ProviderId = "gemini-flash",
            LatencyMs = 210,
            SyncStatus = SyncStatus.LocalOnly,
        };
        var rec2 = new RecordingRecord
        {
            CreatedAt = t2,
            UpdatedAt = t2,
            Status = RecordingStatus.CancelledSaved,
            AudioRelativePath = "r2.wav",
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 64_000,
            DurationSeconds = 2.5,
            RawTranscript = "取消錄音測試",
            PolishedText = null,
            ErrorKind = TranscriptionErrorKind.NetworkOffline,
            ErrorMessage = "Offline",
            RetryCount = 2,
            NextRetryAt = t2.AddSeconds(15),
        };

        await vault.InsertRecordingAsync(rec1);
        await vault.InsertRecordingAsync(rec2);

        RecordingRecord? fetched = await vault.GetRecordingAsync(rec1.Id);
        Assert.NotNull(fetched);
        Assert.Equal(rec1.PolishedText, fetched.PolishedText);
        Assert.Equal(rec1.DetectedLanguages, fetched.DetectedLanguages);
        Assert.Equal(rec1.LatencyMs, fetched.LatencyMs);
        Assert.Equal(AudioFormat.M4a, fetched.AudioFormat);

        IReadOnlyList<RecordingRecord> all = await vault.GetRecordingsAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal(rec2.Id, all[0].Id); // Ordered DESC by created_at

        IReadOnlyList<RecordingRecord> completedOnly = await vault.GetRecordingsAsync(status: RecordingStatus.Completed);
        Assert.Single(completedOnly);
        Assert.Equal(rec1.Id, completedOnly[0].Id);

        IReadOnlyList<RecordingRecord> searched = await vault.GetRecordingsAsync(searchQuery: "flowmingo");
        Assert.Single(searched);
        Assert.Equal(rec1.Id, searched[0].Id);
    }

    [Fact]
    public async Task DictionaryCrud_AndJsonImportExport_DeduplicatesCleanly()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();

        var entry1 = new DictionaryEntry
        {
            Term = "Flowmingo",
            Hints = ["佛羅明哥", "flow mingo"],
            Note = "Project name",
            Enabled = true,
        };
        var entry2 = new DictionaryEntry
        {
            Term = "WASAPI",
            Hints = ["瓦薩比"],
            Enabled = false,
        };

        await vault.UpsertDictionaryEntryAsync(entry1);
        await vault.UpsertDictionaryEntryAsync(entry2);

        IReadOnlyList<DictionaryEntry> enabled = await vault.GetDictionaryEntriesAsync(enabledOnly: true);
        Assert.Single(enabled);
        Assert.Equal("Flowmingo", enabled[0].Term);

        string exportedJson = await vault.ExportDictionaryJsonAsync();

        // Import into a second vault, then re-import with an updated hint for same term (case-insensitive) to verify dedupe.
        using var temp2 = new TempVaultDirectory();
        using var vault2 = temp2.CreateVault();

        int firstImportCount = await vault2.ImportDictionaryJsonAsync(exportedJson);
        Assert.Equal(2, firstImportCount);

        string duplicateUpdateJson = """
            [
              {
                "id": "11111111-1111-1111-1111-111111111111",
                "term": "flowmingo",
                "hints": ["佛羅明哥", "flow-mingo"],
                "note": "Updated note",
                "enabled": true,
                "createdAt": "2026-06-01T10:00:00Z",
                "updatedAt": "2026-06-01T12:00:00Z",
                "syncStatus": "localOnly"
              }
            ]
            """;
        _ = await vault2.ImportDictionaryJsonAsync(duplicateUpdateJson);

        IReadOnlyList<DictionaryEntry> merged = await vault2.GetDictionaryEntriesAsync();
        Assert.Equal(2, merged.Count);
        DictionaryEntry mergedFlowmingo = Assert.Single(merged, e => e.Term.Equals("flowmingo", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Updated note", mergedFlowmingo.Note);
    }

    [Fact]
    public async Task RecoverOnStartupAsync_RepairsUnfinalizedWav_MarksCorrupt_AndRescuesDiskOrphans()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        // 1. Stuck 'recording' with unfinalized crash-truncated WAV (0-length header + 6401 PCM bytes).
        Guid stuckValidId = Guid.NewGuid();
        string stuckValidPath = vault.GetAudioFilePath($"{stuckValidId}.wav");
        using (FileStream fs = File.Create(stuckValidPath))
        {
            WavHeaderHelper.WritePlaceholderHeader(fs);
            fs.Write(new byte[6401]);
        }

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = stuckValidId,
            Status = RecordingStatus.Recording,
            AudioRelativePath = $"{stuckValidId}.wav",
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 0,
        });

        // 2. Stuck 'transcribing' with missing audio file.
        Guid stuckMissingId = Guid.NewGuid();
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = stuckMissingId,
            Status = RecordingStatus.Transcribing,
            AudioRelativePath = $"{stuckMissingId}.wav",
            AudioFormat = AudioFormat.Wav,
        });

        // 3. Stuck 'recording' with 0-byte audio file.
        Guid stuckZeroId = Guid.NewGuid();
        await File.WriteAllBytesAsync(vault.GetAudioFilePath($"{stuckZeroId}.wav"), Array.Empty<byte>());
        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = stuckZeroId,
            Status = RecordingStatus.Recording,
            AudioRelativePath = $"{stuckZeroId}.wav",
            AudioFormat = AudioFormat.Wav,
        });

        // 4. Disk orphans: unfinalized .wav, .m4a, and .caf (plus ignored .tmp.m4a).
        string orphanWavPath = vault.GetAudioFilePath("orphan-crash.wav");
        using (FileStream fs = File.Create(orphanWavPath))
        {
            WavHeaderHelper.WritePlaceholderHeader(fs);
            fs.Write(new byte[3200]);
        }

        await File.WriteAllBytesAsync(vault.GetAudioFilePath("orphan-audio.m4a"), new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(vault.GetAudioFilePath("orphan-audio.caf"), new byte[] { 5, 6, 7, 8 });
        await File.WriteAllBytesAsync(vault.GetAudioFilePath("ignored.tmp.m4a"), new byte[] { 9, 9, 9 });

        CrashRecoveryReport report = await vault.RecoverOnStartupAsync(now);

        Assert.Equal([stuckValidId], report.RescuedRecordingIds);
        Assert.Equal(2, report.CorruptedRecordingIds.Count);
        Assert.Contains(stuckMissingId, report.CorruptedRecordingIds);
        Assert.Contains(stuckZeroId, report.CorruptedRecordingIds);
        Assert.Equal(3, report.OrphanRecordingIds.Count);

        RecordingRecord? rescued = await vault.GetRecordingAsync(stuckValidId);
        Assert.NotNull(rescued);
        Assert.Equal(RecordingStatus.RetryingScheduled, rescued.Status);
        Assert.Equal(44 + 6400, rescued.AudioSizeBytes);
        Assert.True(rescued.DurationSeconds > 0);

        WavFileInfo? repairedWav = WavHeaderHelper.ReadWavInfo(stuckValidPath);
        Assert.NotNull(repairedWav);
        Assert.Equal(6400, repairedWav.DataSizeBytes);

        RecordingRecord? corrupted = await vault.GetRecordingAsync(stuckMissingId);
        Assert.NotNull(corrupted);
        Assert.Equal(RecordingStatus.FailedActionRequired, corrupted.Status);
        Assert.Equal(TranscriptionErrorKind.AudioCorrupted, corrupted.ErrorKind);

        WavFileInfo? repairedOrphanWav = WavHeaderHelper.ReadWavInfo(orphanWavPath);
        Assert.NotNull(repairedOrphanWav);
        Assert.Equal(3200, repairedOrphanWav.DataSizeBytes);
    }

    [Fact]
    public async Task DeletionModes_AndSafeAtomicAudioSwap_EnforceZeroAudioLoss()
    {
        using var temp = new TempVaultDirectory();
        using var vault = temp.CreateVault();

        Guid recId = Guid.NewGuid();
        string wavRel = $"{recId}.wav";
        string m4aRel = $"{recId}.m4a";
        string wavFull = vault.GetAudioFilePath(wavRel);
        string m4aFull = vault.GetAudioFilePath(m4aRel);
        await File.WriteAllBytesAsync(wavFull, new byte[] { 1, 2, 3, 4, 5, 6 });

        await vault.InsertRecordingAsync(new RecordingRecord
        {
            Id = recId,
            Status = RecordingStatus.Completed,
            AudioRelativePath = wavRel,
            AudioFormat = AudioFormat.Wav,
            AudioSizeBytes = 6,
            PolishedText = "保留文字內容。",
        });

        // Swap fails if replacement .m4a is missing or 0 bytes -> original .wav MUST stay untouched!
        await File.WriteAllBytesAsync(m4aFull, Array.Empty<byte>());
        VaultException swapEx = await Assert.ThrowsAsync<VaultException>(
            () => vault.SwapAudioFileAsync(recId, m4aRel, AudioFormat.M4a));
        Assert.Equal(VaultErrorKind.InvalidAudioReplacement, swapEx.Kind);
        Assert.True(File.Exists(wavFull));

        // Valid replacement > 0 bytes -> updates DB first, then deletes old .wav!
        await File.WriteAllBytesAsync(m4aFull, new byte[] { 10, 20, 30, 40 });
        RecordingRecord swapped = await vault.SwapAudioFileAsync(recId, m4aRel, AudioFormat.M4a);
        Assert.Equal(m4aRel, swapped.AudioRelativePath);
        Assert.Equal(AudioFormat.M4a, swapped.AudioFormat);
        Assert.Equal(4, swapped.AudioSizeBytes);
        Assert.False(File.Exists(wavFull));
        Assert.True(File.Exists(m4aFull));

        // DeleteAudioOnlyAsync removes file, clears audio metadata, preserves text.
        await vault.DeleteAudioOnlyAsync(recId);
        Assert.False(File.Exists(m4aFull));
        RecordingRecord? afterAudioDelete = await vault.GetRecordingAsync(recId);
        Assert.NotNull(afterAudioDelete);
        Assert.Null(afterAudioDelete.AudioRelativePath);
        Assert.Equal(0, afterAudioDelete.AudioSizeBytes);
        Assert.Equal("保留文字內容。", afterAudioDelete.PolishedText);

        // DeleteRecordAsync removes DB row and file; DeleteRecordsAsync batch cleanup.
        Guid batch1 = Guid.NewGuid();
        Guid batch2 = Guid.NewGuid();
        await File.WriteAllBytesAsync(vault.GetAudioFilePath($"{batch1}.wav"), new byte[] { 1, 2 });
        await File.WriteAllBytesAsync(vault.GetAudioFilePath($"{batch2}.wav"), new byte[] { 3, 4 });
        await vault.InsertRecordingAsync(new RecordingRecord { Id = batch1, AudioRelativePath = $"{batch1}.wav", AudioFormat = AudioFormat.Wav });
        await vault.InsertRecordingAsync(new RecordingRecord { Id = batch2, AudioRelativePath = $"{batch2}.wav", AudioFormat = AudioFormat.Wav });

        await vault.DeleteRecordAsync(recId);
        Assert.Null(await vault.GetRecordingAsync(recId));

        int batchDeleted = await vault.DeleteRecordsAsync([batch1, batch2, Guid.NewGuid()]);
        Assert.Equal(2, batchDeleted);
        Assert.False(File.Exists(vault.GetAudioFilePath($"{batch1}.wav")));
        Assert.False(File.Exists(vault.GetAudioFilePath($"{batch2}.wav")));
    }
}
