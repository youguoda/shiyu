using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

public class ImageEntryTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path_ = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "shiyu-images", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path_);
        }

        public string Path_ { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path_, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FakeImage(int width, int height) : IClipboardImage
    {
        private static long _next;

        public Exception? Fails { get; init; }

        /// <summary>Distinct per instance: two fakes are two copies.</summary>
        public long Fingerprint { get; } = System.Threading.Interlocked.Increment(ref _next);

        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
            => Fails is not null
                ? Task.FromException<RenderedImage>(Fails)
                : Task.FromResult(new RenderedImage(
                    FullPng: [1, 2, 3, 4, 5, 6, 7, 8],
                    ThumbnailPng: [9, 9, 9],
                    width,
                    height,
                    Fingerprint));
    }

    [Fact]
    public async Task A_copied_image_becomes_an_entry_with_a_thumbnail_and_a_file()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new FakeImage(1920, 1080));
        await pipeline.Idle;

        var entry = Assert.Single(store.Recent(limit: 10));
        Assert.Equal(EntryKind.Image, entry.Kind);

        // The thumbnail is a payload: lists are narrow by design (O-22), so
        // the assertion asks the store for the entry the way a reader of the
        // full row would.
        Assert.Equal(new byte[] { 9, 9, 9 }, store.Get(entry.Id)!.ThumbnailPng);
        Assert.Contains("1920×1080", entry.Text);
        Assert.True(entry.HasOriginal);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, File.ReadAllBytes(entry.OriginalPath!));
    }

    [Fact]
    public async Task An_image_that_cannot_be_saved_is_reported_rather_than_vanishing()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        var failures = new List<string>();
        pipeline.ImageFailed += failures.Add;

        clipboard.EmitImage(new FakeImage(100, 100) { Fails = new InvalidOperationException("decode failed") });
        await pipeline.Idle;

        // The user watched themselves copy it; silence would read as a bug.
        Assert.Single(failures);
        Assert.Equal(0, store.Count());
    }

    [Fact]
    public async Task Two_images_copied_in_quick_succession_are_both_recorded_in_order()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, clock, new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new FakeImage(100, 100));
        clock.Advance(TimeSpan.FromSeconds(1));
        clipboard.EmitImage(new FakeImage(200, 200));
        await pipeline.Idle;

        var entries = store.Recent(limit: 10);
        Assert.Equal(2, entries.Count);
        Assert.Contains("200×200", entries[0].Text);
        Assert.Contains("100×100", entries[1].Text);
    }

    // --- duplicate publication collapse (O-36) -----------------------------------
    // The collapse moved from the monitor to the pipeline: the fingerprint
    // only exists after the decode, and the decode now runs off the message
    // thread.

    private sealed class RepeatImage(long fingerprint) : IClipboardImage
    {
        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
            => Task.FromResult(new RenderedImage([1], [1], 800, 600, fingerprint));
    }

    private sealed class DelayedImage(Task<RenderedImage> result) : IClipboardImage
    {
        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default) => result;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    public async Task Mixed_burst_preserves_all_100_arrivals_even_when_images_finish_last(int spacingMs)
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, clock, new ExclusionPolicy(), new ImageArchive(folder.Path_));
        var release = new TaskCompletionSource<RenderedImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new DelayedImage(release.Task);

        // Each copy is published twice. Equal payloads separated by a different
        // type are real copies, even if no image has made it into SQLite yet.
        for (var i = 0; i < 100; i++)
        {
            var source = $"app-{i}";
            for (var publication = 0; publication < 2; publication++)
            {
                switch (i % 6)
                {
                    case 0 or 2: clipboard.Emit("same text", source); break;
                    case 3 or 5: clipboard.EmitFiles([@"C:\fixture.txt"], source); break;
                    default: clipboard.EmitImage(image, source); break;
                }
            }
            clock.Advance(TimeSpan.FromMilliseconds(spacingMs));
        }

        var immediate = store.Count();
        release.SetResult(new RenderedImage([1], [2], 800, 600, 123));
        await pipeline.Idle;

        Assert.Equal(67, immediate);
        var entries = store.Recent(201);
        Assert.Equal(100, entries.Count);
        Assert.Equal(Enumerable.Range(0, 100).Reverse().Select(i => $"app-{i}"), entries.Select(e => e.SourceApp));
        if (spacingMs > 0)
        {
            Assert.Equal(Enumerable.Range(0, 100).Reverse().Select(i => Noon.AddMilliseconds(i * spacingMs)),
                entries.Select(e => e.CreatedAt));
        }
    }

    [Fact]
    public async Task A_late_image_cannot_displace_a_newer_text_copy()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, clock, new ExclusionPolicy(), new ImageArchive(folder.Path_));
        var release = new TaskCompletionSource<RenderedImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.EmitImage(new DelayedImage(release.Task));
        clock.Advance(TimeSpan.FromSeconds(1));
        clipboard.Emit("latest");
        clock.Advance(TimeSpan.FromSeconds(2));
        release.SetResult(new RenderedImage([1], [2], 800, 600, 1));
        await pipeline.Idle;

        Assert.Equal("latest", store.MostRecent()!.Text);
        Assert.Equal(Noon, store.Recent(2)[1].CreatedAt);
    }

    [Fact]
    public async Task A_new_wall_clock_is_not_pinned_to_a_previous_burst()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, clock, new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new RepeatImage(123));
        clipboard.Emit("after image");
        await pipeline.Idle;
        clock.Advance(TimeSpan.FromHours(-1));
        clipboard.Emit("clock adjusted");

        Assert.Equal(Noon.AddHours(-1), Assert.Single(store.Search("clock adjusted", 1)).CreatedAt);
    }

    [Fact]
    public async Task The_same_image_published_twice_is_recorded_once()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new RepeatImage(0xABCDEF));
        clipboard.EmitImage(new RepeatImage(0xABCDEF));
        await pipeline.Idle;

        Assert.Single(store.Recent(limit: 10));
    }

    [Fact]
    public async Task The_same_image_returned_after_text_in_between_is_recorded_again()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new RepeatImage(0xABCDEF));
        clipboard.Emit("text in between");
        clipboard.EmitImage(new RepeatImage(0xABCDEF));
        await pipeline.Idle;

        // Text supersedes: the repeat is a fresh copy, not a phantom
        // republication of the last one.
        Assert.Equal(3, store.Count());
    }

    [Fact]
    public async Task An_image_without_a_fingerprint_is_never_collapsed()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        // Zero is the explicit "cannot hash" marker; two of them must both
        // land rather than the second being mistaken for the first.
        clipboard.EmitImage(new RepeatImage(0));
        clipboard.EmitImage(new RepeatImage(0));
        await pipeline.Idle;

        Assert.Equal(2, store.Count());
    }

    /// <summary>Counts encodes and fails if one is asked for after the pipeline already decided to drop the copy.</summary>
    private sealed class PreparedRepeat(long fingerprint) : IClipboardImage
    {
        public int PrepareCalls;
        public int EncodeCalls;

        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
            => throw new InvalidOperationException("the pipeline should use PrepareAsync");

        public Task<IPreparedImage> PrepareAsync(CancellationToken cancellation = default)
        {
            System.Threading.Interlocked.Increment(ref PrepareCalls);
            return Task.FromResult<IPreparedImage>(new Prepared(fingerprint, this));
        }

        private sealed class Prepared(long fingerprint, PreparedRepeat owner) : IPreparedImage
        {
            public long Fingerprint => fingerprint;

            public Task<RenderedImage> EncodeAsync(CancellationToken cancellation = default)
            {
                System.Threading.Interlocked.Increment(ref owner.EncodeCalls);
                return Task.FromResult(new RenderedImage([1], [2], 800, 600, fingerprint));
            }
        }
    }

    [Fact]
    public async Task A_repeated_publication_is_dropped_before_its_stored_forms_are_encoded()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        var recorded = new List<long>();
        pipeline.ImageRecorded += (id, _) => recorded.Add(id);
        var first = new PreparedRepeat(0xABCDEF);
        var second = new PreparedRepeat(0xABCDEF);
        clipboard.EmitImage(first);
        clipboard.EmitImage(second);
        await pipeline.Idle;

        Assert.Equal(1, first.PrepareCalls);
        Assert.Equal(1, first.EncodeCalls);
        Assert.Equal(1, second.PrepareCalls);
        Assert.Equal(0, second.EncodeCalls);
        Assert.Single(store.Recent(limit: 10));
        Assert.Single(recorded);
        Assert.Single(Directory.GetFiles(folder.Path_));
    }

    [Fact]
    public async Task A_repeat_after_an_intervening_text_is_encoded_and_recorded_again()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        var first = new PreparedRepeat(0xABCDEF);
        var second = new PreparedRepeat(0xABCDEF);
        clipboard.EmitImage(first);
        clipboard.Emit("text in between");
        clipboard.EmitImage(second);
        await pipeline.Idle;

        Assert.Equal(1, first.EncodeCalls);
        Assert.Equal(1, second.EncodeCalls);
        Assert.Equal(3, store.Count());
        Assert.Equal(2, Directory.GetFiles(folder.Path_).Length);
    }

    /// <summary>An old-style implementation that only knows RenderAsync: the default PrepareAsync must wrap it.</summary>
    private sealed class RenderOnlyImage(long fingerprint) : IClipboardImage
    {
        public int Renders;

        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
        {
            System.Threading.Interlocked.Increment(ref Renders);
            return Task.FromResult(new RenderedImage([1], [2], 800, 600, fingerprint));
        }
    }

    [Fact]
    public async Task An_image_that_only_implements_RenderAsync_still_deduplicates_through_the_default_prepare()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        var first = new RenderOnlyImage(0x1234);
        var second = new RenderOnlyImage(0x1234);
        clipboard.EmitImage(first);
        clipboard.EmitImage(second);
        await pipeline.Idle;

        // The default PrepareAsync calls RenderAsync exactly once per image, and
        // the pipeline still collapses the repeat on the fingerprint it returns.
        Assert.Equal(1, first.Renders);
        Assert.Equal(1, second.Renders);
        Assert.Single(store.Recent(limit: 10));
        Assert.Single(Directory.GetFiles(folder.Path_));
    }

    [Fact]
    public async Task A_zero_fingerprint_is_never_collapsed_through_PrepareAsync_even_when_the_last_one_is_zero()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        // Last fingerprint starts at 0; a zero-fingerprint image must still land
        // every time, and must not leave the pipeline thinking it can collapse.
        var first = new PreparedRepeat(0);
        var second = new PreparedRepeat(0);
        clipboard.EmitImage(first);
        clipboard.EmitImage(second);
        await pipeline.Idle;

        Assert.Equal(1, first.EncodeCalls);
        Assert.Equal(1, second.EncodeCalls);
        Assert.Equal(2, store.Count());
        Assert.Equal(2, Directory.GetFiles(folder.Path_).Length);
    }

    /// <summary>Prepare fails (bad bytes or cancellation); the pipeline must report it and leave no trace.</summary>
    private sealed class FailingPrepare(Exception failure) : IClipboardImage
    {
        public int EncodeCalls;

        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
            => throw new InvalidOperationException("the pipeline should use PrepareAsync");

        public Task<IPreparedImage> PrepareAsync(CancellationToken cancellation = default)
            => Task.FromException<IPreparedImage>(failure);
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("cancelled")]
    public async Task A_failed_prepare_is_reported_and_leaves_nothing_behind(string kind)
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        var failures = new List<string>();
        pipeline.ImageFailed += failures.Add;
        var recorded = 0;
        pipeline.ImageRecorded += (_, _) => recorded++;

        Exception failure = kind == "cancelled"
            ? new OperationCanceledException("cancelled")
            : new InvalidDataException("not a png");
        clipboard.EmitImage(new FailingPrepare(failure));
        await pipeline.Idle;

        Assert.Single(failures);
        Assert.Equal(0, store.Count());
        Assert.Equal(0, recorded);
        Assert.Empty(Directory.GetFiles(folder.Path_));
    }

    [Fact]
    public async Task A_failure_clears_the_last_fingerprint_so_the_next_same_image_is_recorded()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        // A first successful image, then a failed one (clears the remembered
        // fingerprint), then the first image again: it must not be collapsed.
        clipboard.EmitImage(new PreparedRepeat(0x5555));
        clipboard.EmitImage(new FailingPrepare(new InvalidDataException("broken")));
        clipboard.EmitImage(new PreparedRepeat(0x5555));
        await pipeline.Idle;

        Assert.Equal(2, store.Count());
        Assert.Equal(2, Directory.GetFiles(folder.Path_).Length);
    }

    [Fact]
    public async Task An_excluded_image_is_never_written_to_disk_at_all()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy(), new ImageArchive(folder.Path_));

        clipboard.EmitImage(new FakeImage(100, 100), excluded: true);
        await pipeline.Idle;

        Assert.Equal(0, store.Count());
        Assert.Empty(Directory.GetFiles(folder.Path_));
    }

    [Fact]
    public void Clearing_an_original_leaves_the_entry_and_its_thumbnail_behind()
    {
        using var database = new TempDatabase();
        using var folder = new TempFolder();
        using var store = EntryStore.Open(database.FilePath);
        var archive = new ImageArchive(folder.Path_);

        var path = archive.Save([1, 2, 3], Noon);
        var saved = store.AppendImage("图片 800×600", [7, 7], path, "test", Noon);

        archive.Delete(path);
        store.ClearOriginal(saved.Id);

        var entry = Assert.Single(store.Recent(limit: 10));

        // This is what stops the history developing holes the user cannot
        // explain once retention starts removing old originals.
        Assert.Equal(EntryKind.Image, entry.Kind);
        Assert.Equal(new byte[] { 7, 7 }, store.Get(entry.Id)!.ThumbnailPng);
        Assert.False(entry.HasOriginal);
    }

    [Fact]
    public void Deleting_an_original_that_is_already_gone_counts_as_success()
    {
        using var folder = new TempFolder();
        var archive = new ImageArchive(folder.Path_);

        Assert.True(archive.Delete(Path.Combine(folder.Path_, "never-existed.png")));
    }

    [Fact]
    public void Two_images_saved_in_the_same_second_do_not_overwrite_each_other()
    {
        using var folder = new TempFolder();
        var archive = new ImageArchive(folder.Path_);

        var first = archive.Save([1], Noon);
        var second = archive.Save([2], Noon);

        Assert.NotEqual(first, second);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(first));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(second));
    }
}

public class SchemaMigrationTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_existing_text_history_survives_the_upgrade_to_image_support()
    {
        using var database = new TempDatabase();

        // A database as the first version of Shiyu left it: three columns and
        // no user_version stamp.
        using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database.FilePath}"))
        {
            old.Open();
            using var create = old.CreateCommand();
            create.CommandText = """
                CREATE TABLE entries (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    text        TEXT    NOT NULL,
                    source_app  TEXT    NULL,
                    created_at  INTEGER NOT NULL
                );
                INSERT INTO entries (text, source_app, created_at)
                VALUES ('written by an older version', 'notepad', 1758542400000);
                """;
            create.ExecuteNonQuery();
        }

        using var store = EntryStore.Open(database.FilePath);

        // Upgrading must not cost the user their history; an empty list after
        // an update, with no explanation, is the worst possible outcome.
        var entry = Assert.Single(store.Recent(limit: 10));
        Assert.Equal("written by an older version", entry.Text);
        Assert.Equal(EntryKind.Text, entry.Kind);
        Assert.Null(entry.ThumbnailPng);
    }

    [Fact]
    public void Opening_an_up_to_date_database_twice_changes_nothing()
    {
        using var database = new TempDatabase();

        using (var first = EntryStore.Open(database.FilePath))
        {
            first.Append("hello", "test", Noon);
        }

        using var second = EntryStore.Open(database.FilePath);

        Assert.Equal(1, second.Count());
    }
}
