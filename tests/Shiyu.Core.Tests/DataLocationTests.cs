using Microsoft.Data.Sqlite;

namespace Shiyu.Core.Tests;

public sealed class DataLocationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shiyu-location-");
    private string At(string name) => Path.Combine(_root.FullName, name);

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Archive_settings_do_not_carry_the_library_location_to_another_machine(bool includeKeys)
    {
        var settings = new AppSettings { DataDirectoryOverride = At("source-library"), HistoryRetentionDays = 90 };
        var json = settings.ToBackupJson(includeKeys);
        Assert.DoesNotContain("source-library", json);
        Assert.True(AppSettings.TryParse(json, out var parsed));
        Assert.Equal("", parsed.DataDirectoryOverride);
        Assert.Equal(90, parsed.HistoryRetentionDays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restoring_legacy_settings_keeps_this_machines_target_and_backup_policy(bool useDefault)
    {
        var local = new AppSettings
        {
            DataDirectoryOverride = useDefault ? "" : At("local"),
            AutoBackupEnabled = true, AutoBackupFolder = At("local-backups"),
        };
        var legacy = new AppSettings { DataDirectoryOverride = At("old"), HistoryRetentionDays = 30 };
        var restored = legacy.ForRestoreOn(local);
        Assert.Equal(local.DataDirectoryOverride, restored.DataDirectoryOverride);
        Assert.True(restored.AutoBackupEnabled);
        Assert.Equal(local.AutoBackupFolder, restored.AutoBackupFolder);
        Assert.Equal(30, restored.HistoryRetentionDays);
    }

    [Fact]
    public void Empty_means_default_and_equivalent_spelling_does_not_require_a_restart()
    {
        var target = DataLocation.Resolve("  ", _root.FullName);
        Assert.NotNull(target);
        Assert.Equal(_root.FullName, target);
        Assert.Equal(target, DataLocation.Resolve(At("."), _root.FullName));
        Assert.True(DataLocation.Same(target, At("other/..")));
        Assert.False(DataLocation.Same(target, At("other")));
        Assert.Null(DataLocation.Resolve("relative/path", _root.FullName));
        Assert.Null(DataLocation.Resolve(Path.GetPathRoot(target)!, _root.FullName));
        Assert.Null(DataLocation.Resolve("bad\0path", _root.FullName));
    }

    [Fact]
    public void Invalid_locations_never_create_a_database_or_replace_existing_files()
    {
        Assert.NotNull(DataLocation.CheckTarget(At("missing")));
        Assert.False(Directory.Exists(At("missing")));
        File.WriteAllText(At("history.db"), "not a library");
        Assert.NotNull(DataLocation.CheckTarget(_root.FullName));
        Assert.Equal("not a library", File.ReadAllText(At("history.db")));
        Assert.NotNull(DataLocation.CheckTarget(At("history.db")));
        Assert.Single(Directory.GetFileSystemEntries(_root.FullName));
    }

    [Fact]
    public void A_dedicated_empty_folder_is_writable_and_its_test_file_is_removed()
    {
        Assert.Null(DataLocation.CheckTarget(_root.FullName));
        Assert.Empty(Directory.GetFileSystemEntries(_root.FullName));
        File.WriteAllText(At("notes.txt"), "unrelated data");
        Assert.NotNull(DataLocation.CheckTarget(_root.FullName));
        Assert.Equal("unrelated data", File.ReadAllText(At("notes.txt")));
    }

    [Fact]
    public void Inspecting_an_older_library_does_not_migrate_it_or_modify_its_contents()
    {
        var path = At("history.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE entries (id INTEGER PRIMARY KEY, text TEXT, source_app TEXT, created_at INTEGER);
                INSERT INTO entries VALUES(1, 'old', 'fixture', 0);
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(path);
        Assert.Null(DataLocation.CheckTarget(_root.FullName));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_newer_or_unrelated_sqlite_database_is_not_changed_or_accepted()
    {
        var path = At("history.db");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE unrelated(id INTEGER);";
        cmd.ExecuteNonQuery();
        Assert.Contains("不是", DataLocation.CheckTarget(_root.FullName));
        cmd.CommandText = """
            CREATE TABLE entries (id INTEGER PRIMARY KEY, text TEXT, source_app TEXT, created_at INTEGER);
            PRAGMA user_version = 999;
            """;
        cmd.ExecuteNonQuery();
        Assert.Contains("更新版本", DataLocation.CheckTarget(_root.FullName));
        cmd.CommandText = "PRAGMA user_version;";
        Assert.Equal(999L, cmd.ExecuteScalar());
    }

    [Fact]
    public void A_file_in_place_of_the_images_folder_is_not_a_usable_target()
    {
        File.WriteAllText(At("images"), "unrelated data");
        Assert.NotNull(DataLocation.CheckTarget(_root.FullName));
        Assert.Equal("unrelated data", File.ReadAllText(At("images")));
    }
}
