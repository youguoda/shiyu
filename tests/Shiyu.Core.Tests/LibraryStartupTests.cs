using Microsoft.Data.Sqlite;

namespace Shiyu.Core.Tests;

public sealed class LibraryStartupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shiyu-restart-");
    private string Default => Path.Combine(_root.FullName, "local");
    private string Settings => Path.Combine(Default, "settings.json");
    private string Target => Path.Combine(_root.FullName, "removable");
    private string Database => Path.Combine(Target, "history.db");

    private string _folderId = "original-volume:folder";
    private string _fileId = "original-volume:database";
    private string Identify(string path) => path == Target ? _folderId : path == Database ? _fileId : "original:" + path;
    public void Dispose() => _root.Delete(true);

    private LibraryStartup Restart() => new(SettingsStore.Load(Settings).Store, Settings, Identify);

    private void Confirm()
    {
        using var source = new LibraryStartup(new SettingsStore(new AppSettings()), Settings, Identify).Open().Store!;
        source.Append("keep", null, DateTimeOffset.UtcNow);
        var (change, error) = LibraryStartup.PrepareSwitch(Default, Target, Default, Identify);
        Assert.Null(error);
        Assert.NotNull(change);
        change.ApplyTo(new AppSettings { TargetLanguage = "French" }, Default).Save(Settings);
    }

    private void ConfirmEmpty()
    {
        Directory.CreateDirectory(Target);
        Confirm();
    }

    private EntryStore? Open() => Restart().Open().Store;

    [Fact]
    public void Missing_confirmed_directory_is_not_recreated_or_replaced_by_an_empty_library()
    {
        ConfirmEmpty();
        Directory.Delete(Target);
        var before = File.ReadAllBytes(Settings);
        using var store = Open();
        Assert.False(Directory.Exists(Target));
        Assert.Null(store);
        Assert.True(File.Exists(Path.Combine(Default, "history.db")));
        Assert.Equal(before, File.ReadAllBytes(Settings));
    }

    [Fact]
    public void New_unrelated_files_after_confirmation_are_not_mixed_with_a_new_library()
    {
        ConfirmEmpty();
        var note = Path.Combine(Target, "keep.txt");
        File.WriteAllText(note, "fixture");
        using var store = Open();
        Assert.False(File.Exists(Database));
        Assert.Null(store);
        Assert.Equal("fixture", File.ReadAllText(note));
    }

    [Fact]
    public void Confirmed_empty_folder_can_create_once_then_missing_database_stops_startup()
    {
        ConfirmEmpty();
        using (var active = Open())
        {
            Assert.NotNull(active);
            Assert.Equal(0, active.Count());
            active.Append("target", null, DateTimeOffset.UtcNow);
        }
        Assert.Null(AppSettings.Load(Settings).PendingLibrary);
        var bytes = File.ReadAllBytes(Settings);
        using (var next = Open()) Assert.Equal("target", Assert.Single(next!.Recent(1)).Text);
        Assert.Equal(bytes, File.ReadAllBytes(Settings));
        File.Move(Database, Database + ".old");
        using var missing = Open();
        Assert.Null(missing);
        Assert.False(File.Exists(Database));
        Assert.Equal(bytes, File.ReadAllBytes(Settings));
    }

    [Fact]
    public void A_different_volume_under_the_same_letter_must_not_receive_new_entries()
    {
        ConfirmEmpty();
        _folderId = "new-volume:folder";
        var startup = Restart();
        Assert.Null(startup.Open().Store);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        _folderId = "original-volume:folder";
        using var retry = startup.Open().Store;
        Assert.NotNull(retry);
    }

    [Fact]
    public void Replacing_a_valid_library_between_confirmation_and_restart_requires_explicit_reselection()
    {
        Directory.CreateDirectory(Target);
        using (var original = EntryStore.CreateLibrary(Database))
            original.Append("old", null, DateTimeOffset.UtcNow);
        Confirm();
        File.Move(Database, Database + ".original");
        using (var other = EntryStore.CreateLibrary(Database))
            other.Append("other", null, DateTimeOffset.UtcNow);
        _fileId = "other-file";
        var bytes = File.ReadAllBytes(Database);
        var startup = Restart();
        Assert.Null(startup.Open().Store);
        Assert.Equal(bytes, File.ReadAllBytes(Database));
        using var chosen = startup.ChooseExisting(Target).Store;
        Assert.Equal("other", Assert.Single(chosen!.Recent(1)).Text);
        Assert.Equal("French", AppSettings.Load(Settings).TargetLanguage);
    }

    [Fact]
    public void Missing_previous_library_is_never_recreated_during_recovery()
    {
        ConfirmEmpty();
        var before = File.ReadAllBytes(Settings);
        File.Move(Path.Combine(Default, "history.db"), Path.Combine(Default, "saved.db"));
        var startup = Restart();
        Assert.Null(startup.ReturnToPrevious().Store);
        Assert.Null(startup.ChooseExisting(Target).Store);
        Assert.False(File.Exists(Path.Combine(Default, "history.db")));
        Assert.False(File.Exists(Database));
        Assert.Equal(before, File.ReadAllBytes(Settings));
    }

    [Fact]
    public void Returning_is_explicit_and_commits_only_after_both_library_and_settings_succeed()
    {
        ConfirmEmpty();
        Directory.Delete(Target);
        var startup = Restart();
        Assert.Null(startup.Open().Store);
        var before = File.ReadAllBytes(Settings);
        using (File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (OperatingSystem.IsWindows())
            {
                var refused = startup.ReturnToPrevious();
                Assert.Null(refused.Store);
                Assert.Contains("设置", refused.Error);
            }
        }
        Assert.Equal(before, File.ReadAllBytes(Settings));
        using (var previous = startup.ReturnToPrevious().Store)
            Assert.Equal("keep", Assert.Single(previous!.Recent(1)).Text);
        var saved = AppSettings.Load(Settings);
        Assert.Equal("", saved.DataDirectoryOverride);
        Assert.Equal("French", saved.TargetLanguage);
        Assert.Null(saved.PendingLibrary);
        using var again = Open();
        Assert.Equal("keep", Assert.Single(again!.Recent(1)).Text);
    }

    [Fact]
    public void New_library_is_retried_only_if_it_is_the_file_created_by_this_startup()
    {
        if (!OperatingSystem.IsWindows()) return;
        ConfirmEmpty();
        var startup = Restart();
        using (File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = startup.Open();
            Assert.Null(failed.Store);
            Assert.Contains("设置", failed.Error);
        }
        Assert.True(File.Exists(Database));
        Assert.NotNull(AppSettings.Load(Settings).PendingLibrary);
        _fileId = "different";
        Assert.Null(startup.Open().Store);
        _fileId = "original-volume:database";
        using var reopened = startup.Open().Store;
        Assert.NotNull(reopened);
        Assert.Null(AppSettings.Load(Settings).PendingLibrary);
    }

    [Fact]
    public void Settings_unavailable_is_distinct_from_first_run_and_can_be_read_again()
    {
        Assert.False(SettingsStore.Load(Settings).Unavailable);
        ConfirmEmpty();
        using (File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.True(SettingsStore.Load(Settings).Unavailable);
        var retry = SettingsStore.Load(Settings);
        Assert.False(retry.Unavailable);
        Assert.Equal(Target, retry.Store.Current.DataDirectoryOverride);
    }

    [Fact]
    public void Inaccessible_or_damaged_database_does_not_start_and_can_be_retried_after_unlock()
    {
        ConfirmEmpty();
        using (Open()) { }
        var restart = Restart();
        using (File.Open(Database, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(restart.Open().Store);
        using (var retry = restart.Open().Store) Assert.NotNull(retry);
        File.WriteAllText(Database, "not sqlite");
        Assert.Null(restart.Open().Store);
        Assert.Equal("not sqlite", File.ReadAllText(Database));
    }

    [Fact]
    public void A_default_folder_with_orphaned_wal_is_not_a_fresh_install()
    {
        Directory.CreateDirectory(Default);
        var wal = Path.Combine(Default, "history.db-wal");
        File.WriteAllText(wal, "recover");
        Assert.Null(Open());
        Assert.False(File.Exists(Path.Combine(Default, "history.db")));
        Assert.Equal("recover", File.ReadAllText(wal));
    }

    [Theory]
    [InlineData(0x70)]
    [InlineData(0x27)]
    public void Windows_full_disk_errors_get_explicit_guidance(int code)
    {
        ConfirmEmpty();
        var failed = Restart().Open(_ => throw new IOException("opaque", unchecked((int)0x80070000) | code));
        Assert.Null(failed.Store);
        Assert.Contains("磁盘空间不足", failed.Error);
        Assert.False(File.Exists(Database));
        Assert.NotNull(AppSettings.Load(Settings).PendingLibrary);
    }

    [Fact]
    public void Legacy_overrides_need_an_existing_recognizable_library_and_cannot_downgrade_a_future_schema()
    {
        new AppSettings { DataDirectoryOverride = Target }.Save(Settings);
        Assert.Null(Open());
        Directory.CreateDirectory(Target);
        Assert.Null(Open());
        using (var db = EntryStore.CreateLibrary(Database))
        {
            using var command = db.Connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 999;";
            command.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(Database);
        Assert.Null(Open());
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Fact]
    public void A_library_cannot_be_switched_into_an_update_cleanup_tree_in_either_direction()
    {
        using var current = new LibraryStartup(new SettingsStore(new AppSettings()), Settings, Identify).Open().Store;
        var nested = Directory.CreateDirectory(Path.Combine(Default, "updates", "staged")).FullName;
        Assert.Null(LibraryStartup.PrepareSwitch(Default, nested, Default, Identify).Change);
        using (EntryStore.CreateLibrary(Path.Combine(nested, "history.db"))) { }
        Assert.Null(LibraryStartup.PrepareSwitch(nested, Default, Default, Identify).Change);
        Assert.Null(Restart().ChooseExisting(nested).Store);
    }

    [Fact]
    public void The_first_guarded_open_binds_an_existing_legacy_default_library()
    {
        Directory.CreateDirectory(Default);
        var db = Path.Combine(Default, "history.db");
        using (var original = EntryStore.CreateLibrary(db))
            original.Append("legacy", null, DateTimeOffset.UtcNow);
        new AppSettings { TargetLanguage = "French" }.Save(Settings);
        using (var activated = Open()) Assert.Equal("legacy", activated!.MostRecent()!.Text);
        Assert.NotNull(AppSettings.Load(Settings).ActiveLibrary);
        File.Move(db, db + ".removed");
        Assert.Null(Open());
        Assert.False(File.Exists(db));
        Assert.Equal("French", AppSettings.Load(Settings).TargetLanguage);
    }

    [Fact]
    public void A_current_version_number_on_a_partial_schema_is_not_enough_to_start()
    {
        Directory.CreateDirectory(Target);
        new AppSettings { DataDirectoryOverride = Target }.Save(Settings);
        using (var db = EntryStore.CreateLibrary(Database))
        {
            using var command = db.Connection.CreateCommand();
            command.CommandText = "DROP TABLE translation_log;";
            command.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(Database);
        using var refused = Open();
        Assert.Null(refused);
        Assert.Equal(before, File.ReadAllBytes(Database));
    }

    [Fact]
    public void A_library_appearing_in_a_previously_empty_folder_is_not_adopted()
    {
        ConfirmEmpty();
        using (EntryStore.CreateLibrary(Database)) { }
        Assert.Null(Open());
        Assert.True(File.Exists(Database));
    }

    [Fact]
    public void Creation_never_overwrites_an_unrelated_file_that_won_the_race()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(Database, "keep");
        Assert.Throws<IOException>(() => EntryStore.CreateLibrary(Database));
        Assert.Equal("keep", File.ReadAllText(Database));
        Assert.Single(Directory.EnumerateFileSystemEntries(Target));
    }

    [Fact]
    public void Full_sqlite_disk_during_creation_is_reported_without_publishing_a_partial_library()
    {
        ConfirmEmpty();
        var before = File.ReadAllBytes(Settings);
        var startup = Restart();
        var failed = startup.Open(path => EntryStore.CreateLibrary(path, connection =>
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA max_page_count=2;";
            cmd.ExecuteNonQuery();
        }));
        Assert.Null(failed.Store);
        Assert.Contains("磁盘空间不足", failed.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        Assert.Equal(before, File.ReadAllBytes(Settings));
        using var retry = startup.Open().Store;
        Assert.NotNull(retry);
    }

    [Fact]
    public void Full_disk_rolls_back_a_real_write_and_history_reopens_unchanged()
    {
        ConfirmEmpty();
        using (var store = Open())
        {
            Assert.NotNull(store);
            store.Append("committed", null, DateTimeOffset.UtcNow);
            using var cmd = store.Connection.CreateCommand();
            cmd.CommandText = "PRAGMA page_count;";
            var pages = (long)cmd.ExecuteScalar()!;
            cmd.CommandText = $"PRAGMA max_page_count={pages};";
            Assert.Equal(pages, cmd.ExecuteScalar());
            var error = Assert.Throws<SqliteException>(() => store.Append(new string('z', 500_000), null, DateTimeOffset.UtcNow));
            Assert.Equal(13, error.SqliteErrorCode);
        }
        using var reopened = Open();
        Assert.Equal("committed", Assert.Single(reopened!.Recent(10)).Text);
    }

    [Fact]
    public void Local_switch_state_never_travels_in_a_backup_or_changes_during_a_restore()
    {
        ConfirmEmpty();
        var local = AppSettings.Load(Settings);
        Assert.NotNull(local.ActiveLibrary);
        Assert.NotNull(local.PendingLibrary);
        foreach (var keys in new[] { false, true })
        {
            var json = local.ToBackupJson(keys);
            Assert.DoesNotContain("original-volume", json);
            Assert.DoesNotContain(_root.Name, json);
        }
        var restored = new AppSettings().ForRestoreOn(local);
        Assert.Equal(local.ActiveLibrary, restored.ActiveLibrary);
        Assert.Equal(local.PendingLibrary, restored.PendingLibrary);
    }
}
