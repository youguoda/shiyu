using System.IO.Compression;
using System.Text;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// A backup is the promise that the history can leave this machine and come
/// back whole: every marker — tags, groups, favourites, notes, pins — has to
/// survive the round trip, a merge must not duplicate what is already there,
/// and a wrong password must fail loudly rather than restore garbage.
/// </summary>
public class BackupTests : IDisposable
{
    private readonly TempDatabase _database = new();

    private readonly string _images;

    private readonly string _file;

    public BackupTests()
    {
        _images = Path.Combine(Path.GetTempPath(), "shiyu-backup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_images);
        _file = Path.Combine(_images, "original.png");
        File.WriteAllBytes(_file, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
    }

    public void Dispose()
    {
        _database.Dispose();
        try
        {
            Directory.Delete(_images, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static readonly DateTimeOffset Noon = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);

    private EntryStore SeededStore()
    {
        var store = EntryStore.Open(_database.FilePath);

        var group = store.CreateGroup("项目甲", "甲");
        var pinned = store.Append("pinned content", "ZCode", Noon);
        store.SetEntryGroup(pinned.Id, group);
        store.SetPinned(pinned.Id, true);
        store.SetNote(pinned.Id, "这是给未来的话");
        store.AddTag(pinned.Id, "待办");
        store.AddTag(pinned.Id, "项目");

        var image = store.AppendImage(
            "图片 8×8", Convert.FromBase64String("iVBORw0KGgo="), _file, "Weixin", Noon.AddMinutes(1));
        store.SetFavorite(image.Id, true);

        store.Append("plain text goes too", "explorer", Noon.AddMinutes(2));
        return store;
    }

    private static byte[] PasswordOf(string password)
        => Encoding.Unicode.GetBytes(password);

    private static void NoStagingLeft(string images)
    {
        Assert.False(Directory.Exists(images + ".import"));
        Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(images)!, Path.GetFileName(images) + ".import-*"));
    }

    [Theory]
    [InlineData("{", false)]
    [InlineData("null", false)]
    [InlineData("""{"BarActions":null}""", false)]
    [InlineData("""{"ExclusionRules":[null]}""", true)]
    [InlineData("""{"ExclusionRules":[{"Kind":0,"Value":null}]}""", false)]
    [InlineData("""{"DataDirectoryOverride":null}""", true)]
    public void Unusable_settings_block_overwrite_before_the_library_changes_but_not_merge(
        string settingsJson, bool sealedArchive)
    {
        using var source = SeededStore();
        var backup = Path.Combine(_images, "settings.shiyubk");
        byte[]? Password() => sealedArchive ? PasswordOf("fixture-passphrase") : null;
        BackupArchive.Export(backup, source, _images, settingsJson, Password());
        using var destination = EntryStore.Open(":memory:");
        var keep = destination.Append("local record", "local", Noon);
        destination.SetPinned(keep.Id, true);
        destination.CreateGroup("local group");
        var images = Directory.CreateDirectory(Path.Combine(_images, "destination")).FullName;
        File.WriteAllBytes(Path.Combine(images, "local.png"), [9, 8, 7]);
        var before = Snapshot(destination, images);
        var changes = 0;
        destination.Changed += () => changes++;
        var password = Password();
        var refusal = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, destination, images, overwrite: true, password));
        Assert.Contains("设置", refusal.Message);
        Assert.Contains("合并", refusal.Message);
        Assert.DoesNotContain(settingsJson, refusal.Message);
        if (password is not null) Assert.All(password, b => Assert.Equal(0, b));
        Assert.Equal(0, changes);
        Assert.Equal(before, Snapshot(destination, images));
        Assert.True(destination.Get(keep.Id)?.IsPinned);
        NoStagingLeft(images);

        var merged = BackupArchive.Import(backup, destination, images, overwrite: false, Password());
        Assert.Null(merged.SettingsJson);
        Assert.Equal(3, merged.Added);
        Assert.Equal(4, destination.Count());
        Assert.True(destination.Get(keep.Id)?.IsPinned);
        Assert.Equal(1, merged.ImagesRestored);
        NoStagingLeft(images);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("encoding")]
    public void Ambiguous_or_unreadable_archived_settings_are_not_interpreted_as_valid_defaults(string damage)
    {
        var path = Path.Combine(_images, "ambiguous.shiyubk");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            ZipEntry(zip, "manifest.json", """{"Format":1,"Entries":0}""");
            ZipEntry(zip, "entries.json", "[]");
            if (damage == "duplicate")
            {
                ZipEntry(zip, "settings.json", "{}");
                ZipEntry(zip, "settings.json", """{"TranslateBadge":true}""");
            }
            else
            {
                using var stream = zip.CreateEntry("settings.json").Open();
                stream.Write("{\"TargetLanguage\":\""u8);
                stream.WriteByte(0xff);
                stream.Write("\"}"u8);
            }
        }
        using var store = SeededStore();
        var before = Snapshot(store, _images);
        Assert.Throws<BackupException>(() => BackupArchive.Import(path, store, _images, true, null));
        Assert.Equal(before, Snapshot(store, _images));
        NoStagingLeft(_images);
        Assert.Null(BackupArchive.Import(path, store, _images, false, null).SettingsJson);
        Assert.Equal(before, Snapshot(store, _images));
    }

    [Fact]
    public void A_blocked_image_destination_is_reported_after_commit_and_merge_repairs_it()
    {
        using var source = SeededStore();
        var backup = Path.Combine(_images, "retry.shiyubk");
        BackupArchive.Export(backup, source, _images, null, null);
        var blocked = Path.Combine(_images, "destination");
        File.WriteAllText(blocked, "keep");
        using var target = EntryStore.Open(":memory:");
        var result = BackupArchive.Import(backup, target, blocked, true, null);
        Assert.Equal(3, result.Added);
        Assert.Equal(1, result.ImagesNotRestored);
        Assert.Equal(0, result.ImagesRestored);
        Assert.Equal("keep", File.ReadAllText(blocked));
        NoStagingLeft(blocked);
        File.Move(blocked, blocked + ".old");
        var retry = BackupArchive.Import(backup, target, blocked, false, null);
        Assert.Equal(0, retry.ImagesNotRestored);
        Assert.Equal(1, retry.ImagesRestored);
        Assert.Equal(0, retry.Added);
        Assert.Equal(3, target.Count());
        Assert.Equal(File.ReadAllBytes(_file), File.ReadAllBytes(Path.Combine(blocked, "original.png")));
    }

    private sealed class StopDuringSeal : IProgress<string>
    {
        public bool Reached { get; private set; }
        public void Report(string value)
        {
            if (!value.Contains("加密")) return;
            Reached = true;
            throw new IOException("full", unchecked((int)0x80070070));
        }
    }

    [Fact]
    public void An_interrupted_seal_preserves_the_last_good_encrypted_backup()
    {
        using var store = SeededStore();
        var target = Path.Combine(_images, "last.shiyubk");
        BackupArchive.Export(target, store, _images, null, PasswordOf("old"));
        var before = File.ReadAllBytes(target);
        var files = Directory.GetFiles(_images).Order().ToArray();
        store.Append("not in old backup", null, Noon);
        var progress = new StopDuringSeal();
        var password = PasswordOf("new");
        var failure = Record.Exception(() => BackupArchive.Export(target, store, _images, null, password, progress));
        Assert.True(progress.Reached);
        Assert.Equal(before, File.ReadAllBytes(target));
        Assert.Equal(files, Directory.GetFiles(_images).Order());
        Assert.All(password, b => Assert.Equal(0, b));
        Assert.Contains("磁盘空间不足", Assert.IsType<BackupException>(failure).Message);
        using var restored = EntryStore.Open(":memory:");
        Assert.Equal(3, BackupArchive.Import(target, restored, _images, true, PasswordOf("old")).Added);
    }

    [Fact]
    public void Import_and_export_never_clean_an_unrelated_staging_path()
    {
        using var store = SeededStore();
        var target = Path.Combine(_images, "copy.shiyubk");
        var occupied = target + ".staging";
        File.WriteAllText(occupied, "keep");
        var otherImages = Path.Combine(_images, "restored");
        var other = Directory.CreateDirectory(otherImages + ".import").FullName;
        var note = Path.Combine(other, "keep.txt");
        File.WriteAllText(note, "keep");
        BackupArchive.Export(target, store, _images, null, null);
        Assert.Equal("keep", File.ReadAllText(occupied));
        using var restored = EntryStore.Open(":memory:");
        Assert.Equal(3, BackupArchive.Import(target, restored, otherImages, true, null).Added);
        Assert.Equal("keep", File.ReadAllText(note));
        Assert.Single(Directory.GetDirectories(_images, "restored.import*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sqlite_full_rolls_back_the_whole_import_and_allows_a_retry(bool overwrite)
    {
        using var source = SeededStore();
        source.Append(new string('x', 400_000), null, Noon);
        var backup = Path.Combine(_images, "full.shiyubk");
        BackupArchive.Export(backup, source, _images, null, null);
        var images = Directory.CreateDirectory(Path.Combine(_images, "destination")).FullName;
        using var database = new TempDatabase();
        using var target = EntryStore.Open(database.FilePath);
        var row = target.Append("keep", null, Noon);
        target.SetFavorite(row.Id, true);
        target.AddTag(row.Id, "keep");
        var before = Snapshot(target, images);
        using var cmd = target.Connection.CreateCommand();
        cmd.CommandText = "PRAGMA page_count;";
        var pages = (long)cmd.ExecuteScalar()!;
        cmd.CommandText = $"PRAGMA max_page_count={pages};";
        Assert.Equal(pages, cmd.ExecuteScalar());
        int changes = 0;
        target.Changed += () => changes++;
        var failure = Assert.Throws<BackupException>(() => BackupArchive.Import(backup, target, images, overwrite, null));
        Assert.Equal(0, changes);
        Assert.Equal(before, Snapshot(target, images));
        Assert.True(target.Get(row.Id)!.Favorite);
        Assert.Empty(Directory.GetDirectories(_images, "destination.import*"));
        Assert.Contains("磁盘空间不足", failure.Message);
        cmd.CommandText = "PRAGMA max_page_count=100000;";
        cmd.ExecuteNonQuery();
        var retried = BackupArchive.Import(backup, target, images, overwrite, null);
        Assert.Equal(4, retried.Added);
        Assert.Equal(overwrite ? 4 : 5, target.Count());
        Assert.Equal(1, changes);
        Assert.Equal(1, retried.ImagesRestored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Saved_expressions_round_trip_without_linking_to_local_row_numbers(bool overwrite)
    {
        using var store = EntryStore.Open(_database.FilePath);
        var src = store.Append("上位机", "notes", Noon);
        var book = new ExpressionBook(store, () => new ExclusionPolicy(), new TestClock(Noon));
        book.Save(src.Text, "Host PC", "notes", isTerm: true);
        book.Save("主控机", "Host PC");
        var file = Path.Combine(_images, "expressions.shiyubk");
        BackupArchive.Export(file, store, _images, null, PasswordOf("case"));

        using var targetDb = new TempDatabase();
        using var target = EntryStore.Open(targetDb.FilePath);
        var unrelated = target.Append("unrelated", "other", Noon);
        Assert.Equal(src.Id, unrelated.Id);
        target.Append("Host PC", "other", Noon);
        target.Append(src.Text, "notes", Noon);
        BackupArchive.Import(file, target, _images, overwrite, PasswordOf("case"));
        var pairs = target.Find(new HistoryFilter { Expressions = ExpressionFilter.All }, 10);
        Assert.Equal(2, pairs.Count);
        var term = Assert.Single(pairs, row => row.Expression!.IsTerm);
        Assert.True(term.Favorite);
        Assert.Equal("notes", term.Expression!.SourceApp);
        Assert.Equal(src.Text, term.Expression.Original);
        Assert.NotNull(term.TranslatedFrom);
        Assert.NotEqual(unrelated.Id, term.TranslatedFrom);
        Assert.Equal(src.Text, target.Get(term.TranslatedFrom!.Value)!.Text);
        Assert.Null(Assert.Single(pairs, row => !row.Expression!.IsTerm).TranslatedFrom);
        Assert.Equal(0, BackupArchive.Import(file, target, _images, false, PasswordOf("case")).Added);
    }

    [Fact]
    public void A_merge_cannot_attach_a_snapshot_with_unknown_origin_to_a_different_app()
    {
        using var store = EntryStore.Open(_database.FilePath);
        store.Append("same", null, Noon);
        var book = new ExpressionBook(store, () => new ExclusionPolicy(), new TestClock(Noon));
        book.Save("same", "译文");
        Assert.NotNull(Assert.Single(book.Lookup("")).TranslatedFrom);
        var file = Path.Combine(_images, "source.shiyubk");
        BackupArchive.Export(file, store, _images, null, null);

        using var targetDb = new TempDatabase();
        using var target = EntryStore.Open(targetDb.FilePath);
        target.Append("same", "other", Noon);
        BackupArchive.Import(file, target, _images, false, null);
        var merged = Path.Combine(_images, "merged.shiyubk");
        BackupArchive.Export(merged, target, _images, null, null);
        BackupArchive.Import(merged, target, _images, true, null);
        var pair = Assert.Single(target.Find(new HistoryFilter { Expressions = ExpressionFilter.All }, 10));
        Assert.Null(pair.TranslatedFrom);
        Assert.Null(pair.Expression!.SourceApp);
        Assert.Equal("same", pair.Expression.Original);
    }

    [Fact]
    public void An_unencrypted_round_trip_restores_every_marker()
    {
        using var store = SeededStore();
        var backup = Path.Combine(_images, "plain.shiyubk");

        var counts = BackupArchive.Export(backup, store, _images, settingsJson: "{}", passwordUtf16: null);
        Assert.Equal(3, counts.Entries);

        store.ClearAll();
        Assert.Equal(0, store.Count());

        var outcome = BackupArchive.Import(
            backup, store, _images, overwrite: true, passwordUtf16: null);

        Assert.Equal(3, outcome.Added);
        Assert.Equal("{}", outcome.SettingsJson);
        var restored = store.Recent(limit: 10);
        Assert.Equal(3, restored.Count);

        var pinnedBack = restored.Single(entry => entry.Text == "pinned content");
        Assert.True(pinnedBack.IsPinned);
        Assert.Equal("这是给未来的话", pinnedBack.Note);
        Assert.Equal(["待办", "项目"], pinnedBack.Tags);
        Assert.Equal("项目甲", store.GroupOf(pinnedBack)!.Name);

        var imageBack = restored.Single(entry => entry.Kind == EntryKind.Image);
        Assert.True(imageBack.Favorite);
        Assert.NotNull(store.Get(imageBack.Id)!.ThumbnailPng);
        Assert.True(File.Exists(imageBack.OriginalPath));

        var group = Assert.Single(store.Groups());
        Assert.Equal("甲", group.Icon);
    }

    [Fact]
    public void Backup_keeps_searchable_image_words_and_original_size_without_the_original_file()
    {
        using var store = EntryStore.Open(_database.FilePath);
        var image = store.AppendImage("截图", [1, 2], _file, "Snip", Noon, 1920, 1080);
        store.SetOcrText(image.Id, "截图内的交付时间");
        store.ClearOriginal(image.Id);
        var backup = Path.Combine(_images, "searchable.shiyubk");
        BackupArchive.Export(backup, store, _images, null, PasswordOf("round trip"));

        BackupArchive.Import(backup, store, _images, overwrite: true, PasswordOf("round trip"));

        var restored = Assert.Single(store.Search("交付时间", 10));
        Assert.Equal("截图内的交付时间", restored.OcrText);
        Assert.Null(restored.OriginalPath);
        Assert.Equal((1920, 1080), (restored.ImageWidth, restored.ImageHeight));
    }

    [Fact]
    public void Merge_distinguishes_images_with_no_words_from_those_not_yet_recognised()
    {
        using var store = EntryStore.Open(_database.FilePath);
        var empty = store.AppendImage("empty", [1], _file, "Snip", Noon);
        store.SetOcrText(empty.Id, "");
        var second = Path.Combine(_images, "second.png");
        File.Copy(_file, second);
        store.AppendImage("pending", [2], second, "Snip", Noon.AddMinutes(1));
        var backup = Path.Combine(_images, "merge-images.shiyubk");
        BackupArchive.Export(backup, store, _images, null, null);
        store.ClearAll();
        store.Append("local", "test", Noon);

        var result = BackupArchive.Import(backup, store, _images, overwrite: false, null);

        Assert.Equal(2, result.Added);
        Assert.Equal(3, store.Count());
        var (pendingId, _) = Assert.Single(store.ImagesAwaitingText(10));
        Assert.Equal("pending", store.Get(pendingId)!.Text);
        Assert.Equal("", Assert.Single(store.Search("empty", 10)).OcrText);
    }

    [Fact]
    public void Restores_encrypted_archive_written_by_release_0_18_4()
    {
        // 由已发布的 0.18.4 Shiyu.Core 导出，只有合成条目。不能用当前写入器生成，
        // 否则读写一起改变了口令编码或派生参数时，往返测试仍会通过。
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "backup-0.18.4.shiyubk.b64");
        var backup = Path.Combine(_images, "legacy.shiyubk");
        File.WriteAllBytes(backup, Convert.FromBase64String(File.ReadAllText(fixture)));
        using var store = EntryStore.Open(_database.FilePath);
        var result = BackupArchive.Import(backup, store, _images, overwrite: true, PasswordOf("兼容测试-0184"));

        Assert.Equal(1, result.Added);
        Assert.Equal("{}", result.SettingsJson);
        var entry = Assert.Single(store.Recent(limit: 10));
        Assert.Equal("0.18.4 示例", entry.Text);
        Assert.Equal("旧版备注", entry.Note);
        Assert.True(entry.Favorite);
    }

    [Fact]
    public void An_encrypted_round_trip_works_and_a_wrong_password_refuses()
    {
        using var store = SeededStore();
        var backup = Path.Combine(_images, "sealed.shiyubk");

        BackupArchive.Export(backup, store, _images, settingsJson: null, PasswordOf("correct horse"));

        var magic = File.ReadAllBytes(backup);
        Assert.Equal("SHIYUBK1"u8.ToArray(), magic.Take(8).ToArray());

        var wrong = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, store, _images, overwrite: false, PasswordOf("battery staple")));
        Assert.Contains("口令", wrong.Message);

        store.ClearAll();
        var outcome = BackupArchive.Import(
            backup, store, _images, overwrite: true, PasswordOf("correct horse"));
        Assert.Equal(3, outcome.Added);
    }

    [Fact]
    public void An_encrypted_backup_refuses_to_open_without_a_password()
    {
        using var store = SeededStore();
        var backup = Path.Combine(_images, "locked.shiyubk");
        BackupArchive.Export(backup, store, _images, settingsJson: null, PasswordOf("secret"));

        var error = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, store, _images, overwrite: false, passwordUtf16: null));
        Assert.Contains("口令", error.Message);
    }

    [Fact]
    public void Merging_twice_adds_once_and_skips_the_rest()
    {
        using var store = SeededStore();
        var backup = Path.Combine(_images, "merge.shiyubk");
        BackupArchive.Export(backup, store, _images, settingsJson: null, passwordUtf16: null);

        var first = BackupArchive.Import(
            backup, store, _images, overwrite: false, passwordUtf16: null);
        Assert.Equal(3, first.SkippedExisting);
        Assert.Equal(0, first.Added);
        Assert.Null(first.SettingsJson);

        using var otherDb = new TempDatabase();
        using var other = EntryStore.Open(otherDb.FilePath);
        other.Append("something new", "ZCode", Noon);
        BackupArchive.Import(
            backup, other, _images, overwrite: false, passwordUtf16: null);

        Assert.Equal(4, other.Count());
        Assert.Single(other.Recent(limit: 10), entry => entry.Text == "something new");
    }

    [Fact]
    public void A_merge_decides_duplicates_by_content_not_timestamp()
    {
        using var store = EntryStore.Open(_database.FilePath);
        store.Append("same words", "ZCode", Noon);

        using var timeDb = new TempDatabase();
        using var other = EntryStore.Open(timeDb.FilePath);
        other.Append("same words", "another machine", Noon.AddYears(1));

        var backup = Path.Combine(_images, "time.shiyubk");
        BackupArchive.Export(backup, other, _images, settingsJson: null, passwordUtf16: null);

        var outcome = BackupArchive.Import(
            backup, store, _images, overwrite: false, passwordUtf16: null);
        Assert.Equal(1, outcome.SkippedExisting);
        Assert.Equal(0, outcome.Added);
    }

    [Fact]
    public void A_foreign_or_broken_file_is_refused_with_plain_words()
    {
        using var store = EntryStore.Open(_database.FilePath);

        var junk = Path.Combine(_images, "junk.shiyubk");
        File.WriteAllBytes(junk, "definitely not a backup"u8.ToArray());
        var error = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(junk, store, _images, overwrite: false, passwordUtf16: null));
        Assert.Contains("拾语", error.Message);

        var truncated = Path.Combine(_images, "cut.shiyubk");
        File.WriteAllBytes(truncated, "SHIYUBK1"u8.ToArray());
        Assert.Throws<BackupException>(() =>
            BackupArchive.Import(truncated, store, _images, overwrite: false, PasswordOf("x")));

        // A refused import leaves what was there.
        store.Append("survivor", "ZCode", Noon);
        Assert.Throws<BackupException>(() =>
            BackupArchive.Import(junk, store, _images, overwrite: false, passwordUtf16: null));
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void Overwrite_import_replaces_history_entirely()
    {
        using var store = SeededStore();
        store.Append("extra that should vanish", "ZCode", Noon.AddHours(1));

        var backup = Path.Combine(_images, "replace.shiyubk");
        BackupArchive.Export(backup, store, _images, settingsJson: null, passwordUtf16: null);

        using var targetDb = new TempDatabase();
        using var target = EntryStore.Open(targetDb.FilePath);
        target.Append("old world", "explorer", Noon);
        var outcome = BackupArchive.Import(
            backup, target, _images, overwrite: true, passwordUtf16: null);

        Assert.Equal(4, outcome.Added);
        Assert.Equal(4, target.Count());
        Assert.DoesNotContain(target.Recent(limit: 20), entry => entry.Text == "old world");
    }

    [Fact]
    public void The_password_buffer_is_wiped_after_use()
    {
        using var store = SeededStore();
        var backup = Path.Combine(_images, "wipe.shiyubk");
        var password = PasswordOf("wipe me");

        BackupArchive.Export(backup, store, _images, settingsJson: null, password);

        Assert.All(password, bitten => Assert.Equal(0, bitten));
    }

    [Fact]
    public void The_fingerprint_ignores_when_and_counts_content()
    {
        var one = new Entry(1, "text", "a", Noon);
        var two = new Entry(2, "text", "b", Noon.AddYears(3)) { Favorite = true, Note = "renamed" };
        var three = new Entry(3, "different", "a", Noon);

        Assert.Equal(ContentFingerprint.Of(one), ContentFingerprint.Of(two));
        Assert.NotEqual(ContentFingerprint.Of(one), ContentFingerprint.Of(three));
    }

    // --- atomicity (O-03) ---------------------------------------------------

    /// <summary>
    /// A moment-in-time picture of the library and its images — one string, so
    /// two pictures compare by content and a diff names what moved.
    /// </summary>
    private static string Snapshot(EntryStore store, string imagesDirectory)
        => string.Join("|",
            store.Count(),
            string.Join(",", store.Recent(limit: 100).Select(entry => entry.Text).OrderBy(text => text)),
            string.Join(",", store.Groups().Select(group => group.Name + (group.Hidden ? "!" : "")).OrderBy(name => name)),
            string.Join(",", store.AllTags().OrderBy(tag => tag)),
            Directory.Exists(imagesDirectory)
                ? string.Join(",", Directory.GetFiles(imagesDirectory).Select(Path.GetFileName).OrderBy(name => name))
                : string.Empty);

    [Fact]
    public void An_overwrite_that_fails_part_way_leaves_the_library_and_the_images_exactly_as_they_were()
    {
        using var source = SeededStore();
        var backup = Path.Combine(_images, "half.shiyubk");
        BackupArchive.Export(backup, source, _images, settingsJson: null, passwordUtf16: null);

        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("old world", "explorer", Noon);
        store.CreateGroup("旧分组");
        File.WriteAllBytes(Path.Combine(_images, "existing.png"), [9, 9, 9, 9]);

        // Fails the import after the clear, on the very first insert — the
        // point where the old implementation had already committed an empty
        // history. RAISE(ABORT) is what a constraint or disk failure looks
        // like to SqliteTransaction; a TEMP trigger leaves no schema trace
        // once the connection is gone.
        using (var sabotage = store.Connection.CreateCommand())
        {
            sabotage.CommandText = """
                CREATE TEMP TRIGGER break_import AFTER INSERT ON entries
                BEGIN SELECT RAISE(ABORT, 'import cut short'); END;
                """;
            sabotage.ExecuteNonQuery();
        }

        var before = Snapshot(store, _images);
        var failure = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, store, _images, overwrite: true, passwordUtf16: null));

        Assert.Contains("撤回", failure.Message);
        Assert.Equal(before, Snapshot(store, _images));
        NoStagingLeft(_images);

        // And the library is still usable: removing the fault and retrying
        // lands the whole import, images included.
        using (var repair = store.Connection.CreateCommand())
        {
            repair.CommandText = "DROP TRIGGER break_import;";
            repair.ExecuteNonQuery();
        }

        var outcome = BackupArchive.Import(backup, store, _images, overwrite: true, passwordUtf16: null);
        Assert.Equal(3, outcome.Added);
        // The original was already on disk from the fixture, so nothing moves;
        // the entry still points at a file that is there.
        Assert.True(File.Exists(Path.Combine(_images, "original.png")));
    }

    [Theory]
    [InlineData(2, 0, 0, "different source", "fixture")]
    [InlineData(2, 0, 0, "source", "different app")]
    [InlineData(2, 0, 0, "   ", "fixture")]
    [InlineData(2, 0, 1, "source", "fixture")]
    [InlineData(2, 2, 0, "source", "fixture")]
    [InlineData(3, 0, 0, "source", "fixture")]
    [InlineData(-1, 0, 0, "source", "fixture")]
    public void Corrupt_pair_reference_is_rejected_before_overwriting_the_current_history(
        int number, int sourceKind, int targetKind, string original, string app)
    {
        var file = Path.Combine(_images, "broken-link.shiyubk");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            ZipEntry(zip, "manifest.json", """{"Format":1,"CreatedAtMs":0,"Entries":3,"Images":1,"Encrypted":false}""");
            ZipEntry(zip, "images/original.png", "must not replace local image");
            ZipEntry(zip, "entries.json", $$$"""
                [
                  {"Text":"image","Kind":1,"OriginalImage":"original.png","Files":[],"Tags":[]},
                  {"Text":"source","Kind":{{{sourceKind}}},"SourceApp":"fixture","Files":[],"Tags":[]},
                  {"Text":"target","Kind":{{{targetKind}}},"SourceApp":"Shiyu","Files":[],"Tags":[],
                   "Expression":{"Original":"{{{original}}}","SourceApp":"{{{app}}}","IsTerm":true},"OriginalNumber":{{{number}}}}
                ]
                """);
        }
        using var store = SeededStore();
        var book = new ExpressionBook(store, () => new ExclusionPolicy(), new TestClock(Noon));
        book.Save("原文", "translation");
        var before = Assert.Single(book.Lookup(""));
        var history = Snapshot(store, _images);
        var image = File.ReadAllBytes(_file);
        var changes = 0;
        store.Changed += () => changes++;
        Assert.Throws<BackupException>(() => BackupArchive.Import(file, store, _images, true, null));
        Assert.Equal(0, changes);
        Assert.Equal(history, Snapshot(store, _images));
        Assert.Equal(image, File.ReadAllBytes(_file));
        var after = Assert.Single(book.Lookup(""));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Expression, after.Expression);
        Assert.Equal(before.Text, after.Text);
        NoStagingLeft(_images);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("""[{"Text":null,"Files":[],"Tags":[]}]""")]
    [InlineData("""[{"Text":"entry","Files":null,"Tags":[]}]""")]
    [InlineData("""[{"Text":"entry","Files":[],"Tags":null}]""")]
    public void A_missing_or_incomplete_row_is_not_a_request_to_clear_the_library(string entries)
    {
        var file = Path.Combine(_images, "incomplete.shiyubk");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            ZipEntry(zip, "manifest.json", """{"Format":1,"Entries":1}""");
            ZipEntry(zip, "entries.json", entries);
        }
        using var store = SeededStore();
        var before = Snapshot(store, _images);
        Assert.Throws<BackupException>(() => BackupArchive.Import(file, store, _images, true, null));
        Assert.Equal(before, Snapshot(store, _images));
        NoStagingLeft(_images);
    }

    [Fact]
    public void A_backup_with_unreadable_entries_is_refused_before_a_single_row_changes()
    {
        var backup = Path.Combine(_images, "corrupt.shiyubk");
        using (var zip = ZipFile.Open(backup, ZipArchiveMode.Create))
        {
            ZipEntry(zip, "manifest.json", """{"Format":1,"CreatedAtMs":0,"Entries":2,"Images":0,"Encrypted":false}""");
            ZipEntry(zip, "groups.json", "[]");
            ZipEntry(zip, "settings.json", "{}");
            ZipEntry(zip, "entries.json", "[{\"Text\":\"broken");
        }

        using var store = EntryStore.Open(_database.FilePath);
        store.Append("survivor", "ZCode", Noon);
        var before = Snapshot(store, _images);

        var failure = Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, store, _images, overwrite: true, passwordUtf16: null));
        Assert.Contains("损坏", failure.Message);

        Assert.Equal(before, Snapshot(store, _images));
        NoStagingLeft(_images);
    }

    [Fact]
    public void An_overwrite_into_a_fresh_images_directory_lands_counts_groups_and_originals()
    {
        using var source = SeededStore();
        var backup = Path.Combine(_images, "fresh.shiyubk");
        BackupArchive.Export(backup, source, _images, settingsJson: null, passwordUtf16: null);

        var freshImages = Path.Combine(_images, "fresh-images");
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);

        var outcome = BackupArchive.Import(
            backup, store, freshImages, overwrite: true, passwordUtf16: null);

        Assert.Equal(3, outcome.Added);
        Assert.Equal(1, outcome.ImagesRestored);
        Assert.Equal(1, outcome.GroupsCreated);
        Assert.Equal(3, store.Count());

        var image = store.Recent(limit: 10).Single(entry => entry.Kind == EntryKind.Image);
        Assert.Equal(Path.Combine(freshImages, "original.png"), image.OriginalPath);
        Assert.True(File.Exists(image.OriginalPath));
        Assert.Equal("甲", Assert.Single(store.Groups()).Icon);
        NoStagingLeft(freshImages);
    }

    [Fact]
    public void A_merge_that_fails_part_way_also_rolls_back_to_the_letter()
    {
        using var mergeDb = new TempDatabase();
        using var other = EntryStore.Open(mergeDb.FilePath);
        other.Append("same words", "ZCode", Noon);
        other.Append("brand new", "ZCode", Noon.AddMinutes(1));
        var backup = Path.Combine(_images, "merge-fail.shiyubk");
        BackupArchive.Export(backup, other, _images, settingsJson: null, passwordUtf16: null);

        using var store = EntryStore.Open(_database.FilePath);
        store.Append("same words", "another machine", Noon);

        using (var sabotage = store.Connection.CreateCommand())
        {
            sabotage.CommandText = """
                CREATE TEMP TRIGGER break_merge AFTER INSERT ON entries
                BEGIN SELECT RAISE(ABORT, 'merge cut short'); END;
                """;
            sabotage.ExecuteNonQuery();
        }

        var before = Snapshot(store, _images);
        Assert.Throws<BackupException>(() =>
            BackupArchive.Import(backup, store, _images, overwrite: false, passwordUtf16: null));

        Assert.Equal(before, Snapshot(store, _images));
        NoStagingLeft(_images);
    }

    private static void ZipEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }
}
