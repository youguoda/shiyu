using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class RetentionTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path_ = Path.Combine(Path.GetTempPath(), "shiyu-retention", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path_);
        }

        public string Path_ { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path_, recursive: true); }
            catch (IOException) { }
        }
    }

    private static Entry SaveImage(EntryStore store, ImageArchive archive, DateTimeOffset at)
    {
        var path = archive.Save([1, 2, 3], at);
        return store.AppendImage($"图片 {at:HHmmss}", [9], path, "test", at);
    }

    private static string WriteOriginal(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [9, 9, 9]);
        return path;
    }

    [Fact]
    public void Originals_past_the_retention_period_are_deleted()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);

        var old = SaveImage(store, archive, Noon.AddDays(-40));

        var result = new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        Assert.Equal(1, result.Removed);
        Assert.False(File.Exists(old.OriginalPath!));
    }

    [Fact]
    public void The_entry_and_its_thumbnail_survive_the_cleanup()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        SaveImage(store, archive, Noon.AddDays(-40));

        new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        // This is the whole reason thumbnails live in the database: the history
        // stays complete and explicable after the originals are gone. The list
        // row is narrow (O-22); the payload read goes through Get.
        var entry = Assert.Single(store.Page(limit: 10));
        Assert.Equal(EntryKind.Image, entry.Kind);
        Assert.Equal(new byte[] { 9 }, store.Get(entry.Id)!.ThumbnailPng);
        Assert.False(entry.HasOriginal);
        Assert.Null(entry.OriginalPath);
    }

    [Fact]
    public void Recent_originals_are_left_alone()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var recent = SaveImage(store, archive, Noon.AddDays(-3));

        var result = new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        Assert.Equal(0, result.Total);
        Assert.True(File.Exists(recent.OriginalPath!));
    }

    [Fact]
    public void Text_entries_are_never_cleaned_up_however_old()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        store.Append("something copied years ago", "test", Noon.AddYears(-3));

        new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        // Text is tiny and is exactly what the user goes looking for months
        // later. Retention has no business touching it.
        var entry = Assert.Single(store.Page(limit: 10));
        Assert.Equal("something copied years ago", entry.Text);
    }

    [Fact]
    public void Shortening_the_retention_period_applies_to_what_is_already_stored()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var image = SaveImage(store, archive, Noon.AddDays(-10));
        var service = new RetentionService(store, archive, new TestClock(Noon));

        Assert.Equal(0, service.Sweep(TimeSpan.FromDays(30)).Total);
        Assert.True(File.Exists(image.OriginalPath!));

        Assert.Equal(1, service.Sweep(TimeSpan.FromDays(7)).Removed);
        Assert.False(File.Exists(image.OriginalPath!));
    }

    [Fact]
    public void A_long_unused_installation_clears_its_whole_backlog()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);

        // More than one batch, so the loop that works through a backlog is
        // actually exercised rather than assumed.
        for (var i = 0; i < 250; i++)
        {
            SaveImage(store, archive, Noon.AddDays(-100).AddSeconds(i));
        }

        var result = new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        Assert.Equal(250, result.Removed);
        Assert.Empty(Directory.GetFiles(folder.Path_));
        Assert.Equal(250, store.Count());
    }

    [Fact]
    public void A_full_page_of_locked_originals_does_not_hide_later_expired_images()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var at = Noon.AddDays(-40);
        var locked = archive.Save([1], at);
        // Reuse the locked file to exercise a whole page without opening
        // hundreds of handles. The next sweep can clear all references.
        store.RunInTransaction(() =>
        {
            for (var i = 0; i < 200; i++) store.AppendImage("locked", [9], locked, "test", at);
        });
        var next = SaveImage(store, archive, at.AddMinutes(1));
        var service = new RetentionService(store, archive, new TestClock(Noon));
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = service.Sweep(TimeSpan.FromDays(30));
            Assert.Equal(1, result.Removed);
            Assert.Null(store.Get(next.Id)!.OriginalPath);
            Assert.Equal(200, store.ImagesWithOriginals().Count);
        }

        Assert.Equal(200, service.Sweep(TimeSpan.FromDays(30)).Total);
        Assert.Empty(store.ImagesWithOriginals());
    }

    [Fact]
    public void An_interrupted_sweep_leaves_no_entry_pointing_at_a_missing_file()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var image = SaveImage(store, archive, Noon.AddDays(-40));

        // Exactly the state a crash between the two steps would leave behind:
        // the file gone, the entry still claiming to have it.
        File.Delete(image.OriginalPath!);

        var result = new RetentionService(store, archive, new TestClock(Noon)).Sweep(TimeSpan.FromDays(30));

        Assert.Equal(1, result.Reclaimed);
        Assert.Null(Assert.Single(store.Page(limit: 10)).OriginalPath);
    }

    [Fact]
    public void Sweeping_twice_is_harmless()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        SaveImage(store, archive, Noon.AddDays(-40));
        var service = new RetentionService(store, archive, new TestClock(Noon));

        service.Sweep(TimeSpan.FromDays(30));
        var second = service.Sweep(TimeSpan.FromDays(30));

        Assert.Equal(0, second.Total);
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void An_empty_history_sweeps_to_nothing()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);

        var result = new RetentionService(store, new ImageArchive(folder.Path_), new TestClock(Noon))
            .Sweep(TimeSpan.FromDays(30));

        Assert.Equal(0, result.Total);
    }

    // ── 「历史保留」（评审 2026-10-16 F-13b）：用户选了周期，整条删 ──

    [Fact]
    public void A_history_period_removes_old_entries_of_every_kind_and_their_originals()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        store.Append("old text", "test", Noon.AddDays(-40));
        store.AppendFiles([@"C:\old\report.docx"], "test", Noon.AddDays(-40));
        var image = SaveImage(store, archive, Noon.AddDays(-40));

        var removed = new RetentionService(store, archive, new TestClock(Noon)).SweepHistory(30);

        Assert.Equal(3, removed);
        Assert.Equal(0, store.Count());
        Assert.False(File.Exists(image.OriginalPath!));
    }

    [Fact]
    public void A_history_period_leaves_entries_inside_it_alone()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        store.Append("last week", "test", Noon.AddDays(-7));
        var image = SaveImage(store, archive, Noon.AddDays(-29));

        var removed = new RetentionService(store, archive, new TestClock(Noon)).SweepHistory(30);

        Assert.Equal(0, removed);
        Assert.Equal(2, store.Count());
        Assert.True(File.Exists(image.OriginalPath!));
    }

    [Fact]
    public void A_history_period_keeps_what_deletion_protection_covers()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var starred = store.Append("starred", "test", Noon.AddDays(-90));
        store.SetFavorite(starred.Id, true);
        var pinned = SaveImage(store, archive, Noon.AddDays(-90));
        store.SetPinned(pinned.Id, true);
        store.Append("plain", "test", Noon.AddDays(-90));

        var removed = new RetentionService(store, archive, new TestClock(Noon))
            .SweepHistory(30, keepFavorites: true, keepPinned: true);

        // 与批量删除同一个承诺：收藏与置顶在保护开着时不跟着周期走，钉住的图连原图也留着。
        Assert.Equal(1, removed);
        var survivors = store.Recent(limit: 10).Select(entry => entry.Id).Order().ToList();
        Assert.Equal([starred.Id, pinned.Id], survivors);
        Assert.True(File.Exists(pinned.OriginalPath!));
    }

    [Fact]
    public void Without_protection_a_history_period_takes_favourites_too()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var starred = store.Append("starred", "test", Noon.AddDays(-90));
        store.SetFavorite(starred.Id, true);

        var removed = new RetentionService(store, new ImageArchive(folder.Path_), new TestClock(Noon))
            .SweepHistory(30);

        Assert.Equal(1, removed);
        Assert.Equal(0, store.Count());
    }

    [Fact]
    public void Never_is_the_default_and_keeps_everything()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("something copied years ago", "test", Noon.AddYears(-3));

        var removed = new RetentionService(store, new ImageArchive(folder.Path_), new TestClock(Noon))
            .SweepHistory(new AppSettings().HistoryRetentionDays);

        Assert.Equal(0, removed);
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void A_hand_edited_period_off_the_choices_rounds_toward_keeping_more()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("twenty days old", "test", Noon.AddDays(-20));

        // 设置页显示的是「30 天」，就按 30 天删——不替用户提前删。
        var removed = new RetentionService(store, new ImageArchive(folder.Path_), new TestClock(Noon))
            .SweepHistory(14);

        Assert.Equal(0, removed);
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void The_history_period_round_trips_through_the_settings_file()
    {
        Assert.True(AppSettings.TryParse("{}", out var fresh));
        Assert.Equal(0, fresh.HistoryRetentionDays);

        Assert.True(AppSettings.TryParse(
            System.Text.Json.JsonSerializer.Serialize(new AppSettings { HistoryRetentionDays = 7 }),
            out var changed));
        Assert.Equal(7, changed.HistoryRetentionDays);
    }

    // ── core03-F001: 原图删不掉时不能删行（否则孤儿文件 + 假成功） ──

    [Fact]
    public void History_period_keeps_the_row_when_the_original_is_locked_and_retries_after_unlock()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var locked = SaveImage(store, archive, Noon.AddDays(-40));
        var old = Noon.AddDays(-40);
        store.Append("old text", "test", old);
        store.AppendFiles([@"C:\old\report.docx"], "test", old);
        var service = new RetentionService(store, archive, new TestClock(Noon));
        var lockedPath = locked.OriginalPath!;

        int removed;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = service.SweepHistory(30);
        }

        // The locked original keeps its row (so it is not orphaned); every other
        // old entry — text, files — still goes, and no original is left unreferenced.
        Assert.Equal(2, removed);
        Assert.True(File.Exists(lockedPath));
        Assert.Equal(locked.Id, Assert.Single(store.Page(10)).Id);
        Assert.Equal(lockedPath, store.Get(locked.Id)!.OriginalPath);

        Assert.Equal(1, service.SweepHistory(30));
        Assert.False(File.Exists(lockedPath));
        Assert.Empty(store.Page(10));
    }

    [Fact]
    public void History_period_deletes_rows_with_no_original_even_when_another_original_is_locked()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var locked = SaveImage(store, archive, Noon.AddDays(-40));
        // An image whose original is already gone from disk: Delete reports
        // success for missing files, so the row still goes.
        var missing = store.AppendImage("已无原图", [9], Path.Combine(folder.Path_, "missing.png"), "test", Noon.AddDays(-40));
        // An image whose original path was already cleared (archived only).
        var cleared = SaveImage(store, archive, Noon.AddDays(-40));
        store.ClearOriginal(cleared.Id);

        var service = new RetentionService(store, archive, new TestClock(Noon));
        int removed;
        using (new FileStream(locked.OriginalPath!, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = service.SweepHistory(30);
        }

        Assert.Equal(2, removed);
        Assert.Equal(locked.Id, Assert.Single(store.Page(10)).Id);
        Assert.Null(store.Get(missing.Id));
        Assert.Null(store.Get(cleared.Id));
    }

    [Fact]
    public void History_period_reports_the_actual_removed_count_when_an_original_is_locked()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var locked = SaveImage(store, archive, Noon.AddDays(-40));
        var other = SaveImage(store, archive, Noon.AddDays(-40).AddSeconds(1));

        var removed = default(int);
        using (new FileStream(locked.OriginalPath!, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = new RetentionService(store, archive, new TestClock(Noon)).SweepHistory(30);
        }

        Assert.Equal(1, removed);
        Assert.Null(store.Get(other.Id));
        Assert.False(File.Exists(other.OriginalPath!));
        Assert.NotNull(store.Get(locked.Id));
        Assert.True(File.Exists(locked.OriginalPath!));
    }

    [Fact]
    public void History_period_keeps_protected_originals_locked_or_not()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var pinned = SaveImage(store, archive, Noon.AddDays(-90));
        store.SetPinned(pinned.Id, true);
        var starred = SaveImage(store, archive, Noon.AddDays(-90));
        store.SetFavorite(starred.Id, true);
        var plain = SaveImage(store, archive, Noon.AddDays(-90));

        var service = new RetentionService(store, archive, new TestClock(Noon));
        var kept = default(int);
        using (new FileStream(plain.OriginalPath!, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            kept = service.SweepHistory(30, keepFavorites: true, keepPinned: true);
        }

        // Only the unprotected, unlocked entry goes; the locked one and the
        // protected ones all survive with their originals intact.
        Assert.Equal(0, kept);
        Assert.True(File.Exists(plain.OriginalPath!));
        Assert.True(File.Exists(pinned.OriginalPath!));
        Assert.Equal(3, store.Count());

        var removed = service.SweepHistory(30, keepFavorites: true, keepPinned: true);
        Assert.Equal(1, removed);
        Assert.Null(store.Get(plain.Id));
        Assert.False(File.Exists(plain.OriginalPath!));
        Assert.NotNull(store.Get(pinned.Id));
        Assert.NotNull(store.Get(starred.Id));
        Assert.True(File.Exists(pinned.OriginalPath!));
    }

    [Fact]
    public void History_period_walks_past_a_locked_page_and_removes_later_entries()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var at = Noon.AddDays(-40);
        var lockedPath = WriteOriginal(folder.Path_, "locked.png");
        store.RunInTransaction(() =>
        {
            for (var i = 0; i < 205; i++) store.AppendImage("旧图", [9], lockedPath, "test", at.AddSeconds(i));
        });
        var text = store.Append("old text", "test", at.AddMinutes(10));
        var recent = store.Append("recent text", "test", Noon.AddDays(-1));

        int removed;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = new RetentionService(store, archive, new TestClock(Noon)).SweepHistory(30);
        }

        Assert.Equal(1, removed);
        Assert.Null(store.Get(text.Id));
        Assert.NotNull(store.Get(recent.Id));
        Assert.Equal(205, store.ImagesWithOriginals().Count);
        Assert.True(File.Exists(lockedPath));

        Assert.Equal(205, new RetentionService(store, archive, new TestClock(Noon)).SweepHistory(30));
        Assert.False(File.Exists(lockedPath));
        Assert.Equal(recent.Id, Assert.Single(store.Page(10)).Id);
    }

    [Fact]
    public void History_period_still_removes_unprotected_originals_when_one_locked_file_has_many_rows()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);
        var at = Noon.AddDays(-40);
        var lockedPath = WriteOriginal(folder.Path_, "locked.png");
        var freePath = WriteOriginal(folder.Path_, "free.png");
        store.RunInTransaction(() =>
        {
            for (var i = 0; i < 201; i++) store.AppendImage("旧图", [9], lockedPath, "test", at.AddSeconds(i));
            for (var i = 0; i < 3; i++) store.AppendImage("旧图", [9], freePath, "test", at.AddMinutes(1).AddSeconds(i));
        });
        var oldText = store.Append("old text", "test", at.AddMinutes(2));
        var protectedText = store.Append("protected", "test", at.AddMinutes(3));
        store.SetFavorite(protectedText.Id, true);

        int removed;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = new RetentionService(store, archive, new TestClock(Noon))
                .SweepHistory(30, keepFavorites: true, keepPinned: true);
        }

        Assert.Equal(4, removed);
        Assert.Null(store.Get(oldText.Id));
        Assert.NotNull(store.Get(protectedText.Id));
        Assert.False(File.Exists(freePath));
        Assert.True(File.Exists(lockedPath));
        Assert.Equal(201, store.ImagesWithOriginals().Count);
    }
}
