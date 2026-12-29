#if DEBUG
using System.Diagnostics;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Regression tests for the App-side DEBUG probe signals fixed after the slop audit
/// (appp01-F001, appp01-F005, appp02-F004, probes01-F004): retention image evidence must
/// not short-circuit on a missing row, and the preview-churn summary must report what
/// actually ran.
/// </summary>
public sealed class ProbeSignalSlopRegressionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    private static Entry Image(long id, string label, string? originalPath, DateTimeOffset at)
        => new(id, label, "probe", at)
        {
            Kind = EntryKind.Image,
            OriginalPath = originalPath,
        };

    [Fact]
    public void Retention_image_signals_reject_missing_rows_and_accept_a_cleared_original()
    {
        var folder = Directory.CreateTempSubdirectory("shiyu-retention-probe-");
        try
        {
            // Seed side writes the original, then the image sweep deletes the file and clears OriginalPath.
            var plainPath = Path.Combine(folder.FullName, "plain.png");
            var favoritePath = Path.Combine(folder.FullName, "favorite.png");
            var seed = new RetentionProbe.SeedPaths(plainPath, favoritePath);
            File.WriteAllBytes(plainPath, [1]);
            File.WriteAllBytes(favoritePath, [2]);
            var plain = Image(10, RetentionProbe.PlainImageLabel, plainPath, Noon.AddDays(-10));
            var favorite = Image(11, RetentionProbe.FavoriteImageLabel, favoritePath, Noon.AddDays(-10));
            File.Delete(plainPath);

            var cleared = RetentionProbe.Images(
                plain with { OriginalPath = null }, favorite, seed);
            Assert.False(cleared.ImageGone);
            Assert.True(cleared.OriginalCleared);
            Assert.True(cleared.FileGone);
            Assert.True(cleared.FavoriteKept);
            Assert.True(cleared.FavoriteFileKept);

            // A row whose original is still on disk is not gone, even if its path was cleared.
            File.WriteAllBytes(plainPath, [3]);
            var fileStillThere = RetentionProbe.Images(plain with { OriginalPath = null }, favorite, seed);
            Assert.False(fileStillThere.FileGone);

            // A path that was merely cleared while the file exists, or a row that still points at
            // the deleted file, both prove nothing was actually removed.
            var notCleared = RetentionProbe.Images(plain, favorite, seed);
            Assert.False(notCleared.OriginalCleared);
            Assert.False(notCleared.FileGone);

            // Whole-row deletion by the history sweep must not read as image-retention success.
            var rowDeleted = RetentionProbe.Images(null, favorite, seed);
            Assert.True(rowDeleted.ImageGone);
            Assert.False(rowDeleted.OriginalCleared);
            Assert.False(rowDeleted.FileGone);

            // Protected favourite with a missing row, cleared path, or missing file is not "kept".
            var favoriteRowDeleted = RetentionProbe.Images(plain with { OriginalPath = null }, null, seed);
            Assert.False(favoriteRowDeleted.FavoriteKept);
            Assert.False(favoriteRowDeleted.FavoriteFileKept);

            var favoriteCleared = RetentionProbe.Images(
                plain with { OriginalPath = null }, favorite with { OriginalPath = null }, seed);
            Assert.True(favoriteCleared.FavoriteKept);
            Assert.False(favoriteCleared.FavoriteFileKept);

            File.Delete(favoritePath);
            var favoriteFileDeleted = RetentionProbe.Images(
                plain with { OriginalPath = null }, favorite, seed);
            Assert.False(favoriteFileDeleted.FavoriteFileKept);

            // Absent seed record (or empty path) cannot establish that a file was deleted.
            var noSeed = RetentionProbe.Images(plain with { OriginalPath = null }, favorite, default);
            Assert.True(noSeed.OriginalCleared);
            Assert.False(noSeed.FileGone);
            Assert.False(noSeed.FavoriteFileKept);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Retention_seed_log_records_both_image_originals_and_round_trips()
    {
        var folder = Directory.CreateTempSubdirectory("shiyu-retention-seed-");
        try
        {
            var seedLog = Path.Combine(folder.FullName, "retention-seed.log");
            var plainPath = Path.Combine(folder.FullName, "images", "plain-123456.png");
            var favoritePath = Path.Combine(folder.FullName, "images", "favorite-abcdef.png");
            File.WriteAllText(seedLog, string.Join(Environment.NewLine,
                "seed|e31=1|e31f=2|e31p=3",
                $"image|id=10|original={plainPath}",
                $"imageFav|id=11|original={favoritePath}") + Environment.NewLine);

            var seed = RetentionProbe.ReadSeed(seedLog);
            Assert.Equal(plainPath, seed.PlainOriginal);
            Assert.Equal(favoritePath, seed.FavoriteOriginal);

            // Missing or unrelated lines never take the place of the expected records.
            File.WriteAllText(seedLog, "seed|e31=1" + Environment.NewLine + "image|id=10|original=" + Environment.NewLine);
            var incomplete = RetentionProbe.ReadSeed(seedLog);
            Assert.Null(incomplete.PlainOriginal);
            Assert.Null(incomplete.FavoriteOriginal);

            var missing = RetentionProbe.ReadSeed(Path.Combine(folder.FullName, "absent.log"));
            Assert.Null(missing.PlainOriginal);
            Assert.Null(missing.FavoriteOriginal);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Probe_retention_settings_isolate_image_retention_from_history_retention()
    {
        var folder = Directory.CreateTempSubdirectory("shiyu-retention-sweep-");
        try
        {
            using var store = EntryStore.Open(":memory:");
            var images = new ImageArchive(Path.Combine(folder.FullName, "images"));
            var now = Noon;
            var imageAge = now.AddDays(-10);

            // Same layout RetentionSeed writes: 31-day text, 3-day fresh text, 10-day images
            // (one plain, one favourite), 31-day translation row.
            var oldPlain = store.Append("retention-old-plain-31d", "probe", now.AddDays(-31));
            var fresh = store.Append("retention-fresh-3d", "probe", now.AddDays(-3));
            var plain = Save(store, images, RetentionProbe.PlainImageLabel, imageAge);
            var favorite = Save(store, images, RetentionProbe.FavoriteImageLabel, imageAge);
            store.SetFavorite(favorite.Id, true);
            Assert.True(store.LogTranslation("retention-original", "retention-translated",
                TranslationOrigin.Panel, "standard", now.AddDays(-31)));

            var seed = new RetentionProbe.SeedPaths(plain.OriginalPath, favorite.OriginalPath);
            var service = new RetentionService(store, images, new FixedClock(now));

            // Launch 1's settings change (HistoryRetentionDays 0 -> 30) sweeps 31-day history now.
            var historyDays = 30;
            var imageDays = 7;
            Assert.Equal(1, service.SweepHistory(historyDays, keepFavorites: true, keepPinned: true));
            // Launch 2's startup image sweep removes only expired originals.
            var swept = service.Sweep(TimeSpan.FromDays(imageDays), keepFavorites: true, keepPinned: true);
            Assert.Equal(1, swept.Removed);
            Assert.Equal(0, swept.Reclaimed);

            Assert.Null(store.Get(oldPlain.Id));
            Assert.NotNull(store.Get(fresh.Id));

            var plainAfter = store.Get(plain.Id);
            var favoriteAfter = store.Get(favorite.Id);
            var signals = RetentionProbe.Images(plainAfter, favoriteAfter, seed);
            Assert.False(signals.ImageGone);
            Assert.True(signals.OriginalCleared);
            Assert.True(signals.FileGone);
            Assert.True(signals.FavoriteKept);
            Assert.True(signals.FavoriteFileKept);

            // The counterfactual this test guards: identical 31-day images would be wiped whole
            // by the history sweep and the old probe would have reported a vacuous PASS.
            var oldImage = Save(store, images, "retention-stale-image-31d", now.AddDays(-31));
            var oldSeed = new RetentionProbe.SeedPaths(oldImage.OriginalPath, null);
            service.SweepHistory(historyDays, keepFavorites: true, keepPinned: true);
            var staleSignals = RetentionProbe.Images(store.Get(oldImage.Id), null, oldSeed);
            Assert.True(staleSignals.ImageGone);
            Assert.False(staleSignals.FileGone);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Churn_summary_reports_actual_cycles_and_failed_cycle()
    {
        var success = BarWindow.ChurnSummaryLine(
            cycles: 30, cards: true, visible: true, failedCycle: -1,
            wsBefore: 100L << 20, wsAfter: 112L << 20, handlesBefore: 200, handlesAfter: 207,
            gcBefore: 10L << 20, gcAfter: 9L << 20, originals: 3);

        Assert.StartsWith("churn|cycles=30|cards=True|visible=True|failedCycle=-1|", success);
        Assert.Contains("|wsBeforeMB=100|wsAfterMB=112|wsDeltaMB=12|", success);
        Assert.Contains($"|handlesBefore=200|handlesDelta=7|originals=3", success);
        Assert.DoesNotContain("cycle=", success);

        var failed = BarWindow.ChurnSummaryLine(
            cycles: 7, cards: true, visible: false, failedCycle: 7,
            wsBefore: 100L << 20, wsAfter: 101L << 20, handlesBefore: 200, handlesAfter: 203,
            gcBefore: 10L << 20, gcAfter: 10L << 20, originals: 2);

        // The cycles field is the number of cycles that actually showed the panel, not 30.
        Assert.StartsWith("churn|cycles=7|cards=True|visible=False|failedCycle=7|", failed);
        Assert.Contains("|handlesDelta=3|", failed);
    }

    [Fact]
    public void Churn_seed_drift_reports_cards_false_with_an_error_line()
    {
        var lines = BarWindow.ChurnCardsLines(hasText: true, hasImage: false, hasFiles: true);
        var split = lines.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("churn|cycles=0|cards=False|visible=False|failedCycle=-1", split[0]);
        Assert.Equal("error|churn-cards|text=True|image=False|files=True", split[1]);
    }

    [Fact]
    public void Churn_process_metrics_change_after_work_and_refresh()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var handlesBefore = process.HandleCount;
        var wsBefore = process.WorkingSet64;

        // Allocate and hold unmanaged handles so both counters must move.
        var events = Enumerable.Range(0, 64)
            .Select(_ => new EventWaitHandle(false, EventResetMode.ManualReset))
            .ToArray();
        var hold = new byte[24 << 20];
        Array.Fill(hold, (byte)1);
        GC.KeepAlive(hold);

        process.Refresh();
        var handlesAfter = process.HandleCount;
        var wsAfter = process.WorkingSet64;

        Assert.True(handlesAfter > handlesBefore, $"handles {handlesBefore} -> {handlesAfter}");
        Assert.True(wsAfter > wsBefore, $"working set {wsBefore} -> {wsAfter}");

        foreach (var handle in events) handle.Dispose();
    }

    private static Entry Save(EntryStore store, ImageArchive archive, string label, DateTimeOffset at)
    {
        var path = archive.Save([1, 2, 3], at);
        return store.AppendImage(label, [9], path, "probe", at);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
#endif
