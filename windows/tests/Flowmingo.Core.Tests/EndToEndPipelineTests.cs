using Flowmingo.Core.Audio;
using Flowmingo.Core.Coordinator;
using Flowmingo.Core.Models;
using Flowmingo.Core.Retry;
using Flowmingo.Core.Storage;
using Xunit;

namespace Flowmingo.Core.Tests;

public sealed class EndToEndPipelineTests
{
    [Fact]
    public async Task CrashRestartRecovery_AcrossTwoCoordinatorAndVaultInstances_RescuesAndCompletesUnfinalizedWav()
    {
        using var temp = new TempVaultDirectory();
        var clock = new FakeClock();
        Guid crashedId;

        // Instance 1: Start recording (writes placeholder WAV + DB row in 'recording'), then simulate hard crash (dispose without Stop).
        using (var vault1 = temp.CreateVault())
        {
            var capture1 = new FakeAudioCaptureEngine();
            var deps1 = new DictationCoordinatorDependencies(
                vault1, new FakeTranscriptionProvider(), capture1, new FakeFocusDetector(), new FakeTextInserter(), new FakeApiKeyProvider(), clock: clock);
            using var coordinator1 = new DictationCoordinator(deps1);

            RecordingRecord started = await coordinator1.StartRecordingAsync();
            crashedId = started.Id;
            // Verify unfinalized WAV exists on disk with 0-length data header before crash.
            WavFileInfo? beforeCrash = WavHeaderHelper.ReadWavInfo(vault1.GetAudioFilePath(started.AudioRelativePath!));
            Assert.NotNull(beforeCrash);
            Assert.Equal(0, beforeCrash.DataSizeBytes);
        }

        // Instance 2: Restart app -> BootstrapAsync runs crash recovery -> repairs WAV -> ProcessDueRetriesAsync transcribes it!
        using (var vault2 = temp.CreateVault())
        {
            var provider2 = new FakeTranscriptionProvider
            {
                Handler = _ => Task.FromResult(new TranscriptionResult("crash raw", "崩潰還原後的完整逐字稿。", ["zh-TW"], "gemini-flash", 150)),
            };
            var inserter2 = new FakeTextInserter();
            var deps2 = new DictationCoordinatorDependencies(
                vault2, provider2, new FakeAudioCaptureEngine(), new FakeFocusDetector(), inserter2, new FakeApiKeyProvider(), clock: clock);
            using var coordinator2 = new DictationCoordinator(deps2);

            CrashRecoveryReport report = await coordinator2.BootstrapAsync();
            Assert.Equal([crashedId], report.RescuedRecordingIds);

            WavFileInfo? afterRepair = WavHeaderHelper.ReadWavInfo(vault2.GetAudioFilePath($"{crashedId}.wav"));
            Assert.NotNull(afterRepair);
            Assert.True(afterRepair.DataSizeBytes > 0);

            IReadOnlyList<RecordingRecord> retried = await coordinator2.ProcessDueRetriesAsync();
            RecordingRecord completed = Assert.Single(retried);
            Assert.Equal(crashedId, completed.Id);
            Assert.Equal(RecordingStatus.Completed, completed.Status);
            Assert.Equal("崩潰還原後的完整逐字稿。", completed.PolishedText);
            Assert.Empty(inserter2.InsertedTexts);
        }
    }

    [Fact]
    public async Task ZeroAudioLoss_200SessionStressE2E_ZeroLostRecordingsAndFullDiskConsistency()
    {
        using var temp = new TempVaultDirectory();
        var clock = new FakeClock();
        var capture = new FakeAudioCaptureEngine();
        var compressor = new FakeAudioCompressor();
        var focus = new FakeFocusDetector();
        var inserter = new FakeTextInserter();
        var apiKeyProvider = new FakeApiKeyProvider();

        bool failOffline = false;
        bool failServer = false;
        bool failAuth = false;

        var provider = new FakeTranscriptionProvider
        {
            Handler = _ =>
            {
                if (failAuth)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.AuthInvalid, "401 invalid key");
                }

                if (failOffline)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.NetworkOffline, "Offline");
                }

                if (failServer)
                {
                    throw new TranscriptionException(TranscriptionErrorKind.ServerError, "503 server error");
                }

                return Task.FromResult(new TranscriptionResult("raw", "壓力測試成功。", ["zh-TW"], "gemini-flash", 42));
            },
        };

        int expectedNormalSuccess = 0;
        int expectedRetryRecovered = 0;
        int expectedCancelledSaved = 0;
        int expectedCancelledDiscarded = 0;
        int expectedCrashRescued = 0;
        int expectedAuthFailed = 0;

        using var vault = temp.CreateVault();
        var deps = new DictationCoordinatorDependencies(
            vault, provider, capture, focus, inserter, apiKeyProvider, compressor, clock);
        using var coordinator = new DictationCoordinator(deps);

        for (int i = 0; i < 200; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            failOffline = false;
            failServer = false;
            failAuth = false;
            capture.NextDurationSeconds = 3.0;
            focus.CurrentFocus = new FocusContext(IsTextInputFocused: i % 2 == 0, TargetAppId: "stress.exe:1");

            int scenario = i % 10;
            if (scenario is 0 or 1 or 2 or 3)
            {
                // Normal success (80 sessions)
                _ = await coordinator.StartRecordingAsync();
                RecordingRecord rec = await coordinator.StopRecordingAndTranscribeAsync();
                Assert.Equal(RecordingStatus.Completed, rec.Status);
                expectedNormalSuccess++;
            }
            else if (scenario is 4 or 5)
            {
                // Offline / 5xx retry -> then recover (40 sessions)
                failOffline = scenario == 4;
                failServer = scenario == 5;
                _ = await coordinator.StartRecordingAsync();
                RecordingRecord rec = await coordinator.StopRecordingAndTranscribeAsync();
                Assert.Equal(RecordingStatus.RetryingScheduled, rec.Status);
                expectedRetryRecovered++;
            }
            else if (scenario == 6)
            {
                // >= 2s cancel saved (20 sessions)
                capture.NextDurationSeconds = 2.6;
                _ = await coordinator.StartRecordingAsync();
                await coordinator.CancelRecordingAsync();
                expectedCancelledSaved++;
            }
            else if (scenario == 7)
            {
                // < 2s cancel discarded (20 sessions)
                capture.NextDurationSeconds = 0.8;
                _ = await coordinator.StartRecordingAsync();
                await coordinator.CancelRecordingAsync();
                expectedCancelledDiscarded++;
            }
            else if (scenario == 8)
            {
                // Simulated mid-recording crash: unfinalized WAV + stuck DB row, then crash recovery! (20 sessions)
                Guid crashId = Guid.NewGuid();
                string relPath = $"{crashId}.wav";
                string fullPath = vault.GetAudioFilePath(relPath);
                using (FileStream fs = File.Create(fullPath))
                {
                    WavHeaderHelper.WritePlaceholderHeader(fs);
                    fs.Write(new byte[3200]);
                }

                await vault.InsertRecordingAsync(new RecordingRecord
                {
                    Id = crashId,
                    CreatedAt = clock.UtcNow,
                    UpdatedAt = clock.UtcNow,
                    Status = RecordingStatus.Recording,
                    AudioRelativePath = relPath,
                    AudioFormat = AudioFormat.Wav,
                    AudioSizeBytes = 0,
                });
                CrashRecoveryReport report = await coordinator.BootstrapAsync();
                Assert.Contains(crashId, report.RescuedRecordingIds);
                expectedCrashRescued++;
            }
            else
            {
                // Auth failure -> failedActionRequired (20 sessions)
                failAuth = true;
                _ = await coordinator.StartRecordingAsync();
                RecordingRecord rec = await coordinator.StopRecordingAndTranscribeAsync();
                Assert.Equal(RecordingStatus.FailedActionRequired, rec.Status);
                expectedAuthFailed++;
            }
        }

        // Now network & service recover: wake all retryingScheduled items (40 offline/5xx + 20 crash-rescued = 60).
        failOffline = false;
        failServer = false;
        failAuth = false;
        clock.Advance(TimeSpan.FromMinutes(2));
        IReadOnlyList<RecordingRecord> retriedRecords = await coordinator.ProcessDueRetriesAsync();
        Assert.Equal(expectedRetryRecovered + expectedCrashRescued, retriedRecords.Count);
        Assert.All(retriedRecords, r => Assert.Equal(RecordingStatus.Completed, r.Status));

        // Verify ZERO lost recordings and 100% DB <-> disk consistency across all 200 sessions!
        IReadOnlyList<RecordingRecord> allRecords = await vault.GetRecordingsAsync();
        int expectedPersisted = 200 - expectedCancelledDiscarded;
        Assert.Equal(expectedPersisted, allRecords.Count);

        Assert.Equal(
            expectedNormalSuccess + expectedRetryRecovered + expectedCrashRescued,
            allRecords.Count(r => r.Status == RecordingStatus.Completed));
        Assert.Equal(expectedCancelledSaved, allRecords.Count(r => r.Status == RecordingStatus.CancelledSaved));
        Assert.Equal(expectedAuthFailed, allRecords.Count(r => r.Status == RecordingStatus.FailedActionRequired));
        Assert.Equal(0, allRecords.Count(r => r.Status is RecordingStatus.Recording or RecordingStatus.Transcribing or RecordingStatus.RetryingScheduled));

        // Every single persisted record MUST have its audio file present and > 0 bytes on disk!
        foreach (RecordingRecord record in allRecords)
        {
            Assert.False(string.IsNullOrWhiteSpace(record.AudioRelativePath));
            string fullPath = vault.GetAudioFilePath(record.AudioRelativePath!);
            Assert.True(File.Exists(fullPath), $"Missing audio file for record {record.Id}");
            Assert.True(new FileInfo(fullPath).Length > 0, $"Empty audio file for record {record.Id}");
        }

        // No stray unreferenced or .tmp files on disk!
        HashSet<string> expectedFiles = allRecords
            .Select(r => r.AudioRelativePath!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] actualFiles = Directory.GetFiles(temp.RecordingsDirectoryPath)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .ToArray();

        Assert.Equal(expectedFiles.Count, actualFiles.Length);
        Assert.All(actualFiles, f => Assert.Contains(f, expectedFiles));
    }
}
