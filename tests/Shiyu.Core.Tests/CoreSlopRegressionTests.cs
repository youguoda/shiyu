using Microsoft.Data.Sqlite;

namespace Shiyu.Core.Tests;

/// <summary>
/// 垃圾代码审计后补的 Core 回归：撤销/导入译文时保留 translated_from，以及升级中途
/// 进程退出后重新打开仍能接着迁移、不丢列不炸库。
/// </summary>
public sealed class CoreSlopRegressionTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => _database.Dispose();

    [Fact]
    public void Importing_a_plain_kept_translation_restores_its_original_link()
    {
        var targetDb = new TempDatabase();
        using var store = EntryStore.Open(_database.FilePath);
        var source = store.Append("原文", "notes", Noon);
        var translation = store.AppendTranslation("译文", "Shiyu", Noon.AddSeconds(1), source.Id);
        Assert.Null(translation.Expression);
        Assert.Equal(source.Id, translation.TranslatedFrom);
        var snapshot = store.Get(translation.Id)!;

        using var target = EntryStore.Open(targetDb.FilePath);
        var localSource = target.Append("原文", "notes", Noon);
        target.ImportEntry(snapshot, null);

        var restored = Assert.Single(target.Recent(10), entry => entry.Text == "译文");
        Assert.Equal(localSource.Id, restored.TranslatedFrom);
        Assert.NotNull(restored.TranslatedFrom);
    }

    [Fact]
    public void Early_migration_interrupted_after_html_before_rtf_recovers_on_next_open()
    {
        using (var raw = new SqliteConnection($"Data Source={_database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                CREATE TABLE entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    text TEXT NOT NULL,
                    source_app TEXT NULL,
                    created_at INTEGER NOT NULL,
                    kind INTEGER NOT NULL DEFAULT 0,
                    thumbnail BLOB NULL,
                    original_path TEXT NULL,
                    pinned INTEGER NOT NULL DEFAULT 0,
                    sub_type TEXT NULL,
                    html TEXT NULL
                );
                CREATE TABLE tags (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL COLLATE NOCASE UNIQUE
                );
                CREATE TABLE entry_tags (
                    entry_id INTEGER NOT NULL REFERENCES entries(id) ON DELETE CASCADE,
                    tag_id INTEGER NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
                    PRIMARY KEY (entry_id, tag_id)
                );
                CREATE TABLE applications (
                    name TEXT PRIMARY KEY,
                    icon BLOB NULL
                );
                CREATE TABLE groups (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL,
                    icon TEXT NULL,
                    position INTEGER NOT NULL DEFAULT 0,
                    hidden INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO entries (text, source_app, created_at, sub_type, html)
                VALUES ('在崩溃前留下的内容', 'notes', 1700000000000, 'None', '<b>still here</b>');
                PRAGMA user_version = 5;
                """;
            command.ExecuteNonQuery();
        }

        using (var recovered = EntryStore.Open(_database.FilePath))
        {
            using var command = recovered.Connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('entries') WHERE name IN ('files','group_id','image_width','expression_original');";
            Assert.Equal(4L, (long)command.ExecuteScalar()!);
            command.CommandText = "SELECT html FROM entry_blobs WHERE entry_id = 1;";
            Assert.Equal("<b>still here</b>", (string)command.ExecuteScalar()!);
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)EntryStore.SchemaVersion, (long)command.ExecuteScalar()!);
            Assert.Single(recovered.Search("崩溃前", 5));
        }
    }

    [Fact]
    public void Unversioned_database_with_only_kind_added_is_treated_as_partial_v1()
    {
        using (var raw = new SqliteConnection($"Data Source={_database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                CREATE TABLE entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    text TEXT NOT NULL,
                    source_app TEXT NULL,
                    created_at INTEGER NOT NULL,
                    kind INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO entries (text, source_app, created_at, kind)
                VALUES ('升级中途留下的一行', 'notes', 1700000000000, 0);
                PRAGMA user_version = 0;
                """;
            command.ExecuteNonQuery();
        }

        using (var recovered = EntryStore.Open(_database.FilePath))
        {
            using var command = recovered.Connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('entries') WHERE name IN ('original_path','files','image_width','expression_original');";
            Assert.Equal(4L, (long)command.ExecuteScalar()!);
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)EntryStore.SchemaVersion, (long)command.ExecuteScalar()!);
            Assert.Single(recovered.Recent(10));
        }
    }
}
