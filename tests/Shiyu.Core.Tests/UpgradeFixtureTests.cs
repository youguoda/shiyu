using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Shiyu.Core.Tests;

// Inputs are produced by pinned old writers (tools/checks/generate-upgrades.cs),
// never by deleting columns or changing the version on a current database.
[Collection("settings-io")]
public sealed class UpgradeFixtureTests : IDisposable
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Upgrades");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shiyu-upgrade-");
    private string Settings => Path.Combine(_root.FullName, "settings.json");
    private string Database => Path.Combine(_root.FullName, "history.db");
    public void Dispose() => _root.Delete(recursive: true);

    // The original schema was unversioned. Every new migration must keep
    // the previous writer's output readable, including untagged versions.
    public static IEnumerable<object[]> Schemas =>
        Enumerable.Range(1, EntryStore.SchemaVersion - 1).Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(Schemas))]
    public void Historical_library_migrates_once_and_survives_a_second_startup(int version)
    {
        var encoded = File.ReadAllText(Path.Combine(Fixtures, $"schema-{version:D2}.db.gz.b64"));
        using (var compressed = new MemoryStream(Convert.FromBase64String(encoded)))
        using (var contents = new GZipStream(compressed, CompressionMode.Decompress))
        using (var file = File.Create(Database)) contents.CopyTo(file);

        using (var read = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            read.Open();
            Assert.Equal(version == 1 ? 0 : version, Scalar(read, "PRAGMA user_version;"));
            Assert.Equal(version >= 18 ? 1 : 0,
                Scalar(read, "SELECT COUNT(*) FROM pragma_table_info('entries') WHERE name='expression_original';"));
        }
        var before = File.ReadAllBytes(Database);
        Assert.Null(DataLocation.CheckTarget(_root.FullName, defaultLocation: true));
        Assert.Equal(before, File.ReadAllBytes(Database));

        int revision;
        using (var migrated = Open())
        {
            CheckRows(migrated, version);
            revision = Scalar(migrated.Connection, "PRAGMA schema_version;");
            var row = migrated.Append("迁移后可写", "new", DateTimeOffset.UnixEpoch.AddHours(1));
            Assert.Equal(row.Id, Assert.Single(migrated.Search("迁移后", 5)).Id);
            Assert.True(migrated.Delete(row.Id));
            Assert.Empty(migrated.Search("迁移后", 5));
            if (version >= 2) migrated.SetOcrText(3, "重开后图像索引");
        }

        var committed = File.ReadAllBytes(Settings);
        using var reopened = Open();
        Assert.Equal(revision, Scalar(reopened.Connection, "PRAGMA schema_version;"));
        CheckRows(reopened, version, reopened: true);
        Assert.Equal(committed, File.ReadAllBytes(Settings));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.bad-*"));
    }

    private EntryStore Open()
    {
        var config = SettingsStore.Load(Settings);
        Assert.False(config.Unavailable);
        Assert.Null(config.QuarantinedPath);
        // No drive changes here. LibraryFileIdTests exercises the real Windows IDs.
        var result = new LibraryStartup(config.Store, Settings, path => Path.GetRelativePath(_root.FullName, path)).Open();
        Assert.True(result.Store != null, result.Error);
        return result.Store;
    }

    private static int Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void CheckRows(EntryStore store, int version, bool reopened = false)
    {
        Assert.Equal(EntryStore.SchemaVersion, Scalar(store.Connection, "PRAGMA user_version;"));
        Assert.Equal(0, Scalar(store.Connection, "SELECT COUNT(*) FROM pragma_foreign_key_check;"));
        Assert.Equal(1, Scalar(store.Connection, "SELECT COUNT(*) FROM pragma_integrity_check WHERE integrity_check='ok';"));
        Assert.Equal(11, Scalar(store.Connection, """
            SELECT COUNT(*) FROM sqlite_schema WHERE type='index'
              AND name IN ('idx_entries_translated_from','idx_entries_expression',
                           'idx_entries_recent','idx_translation_log_recent',
                           'idx_entries_favorite','idx_entries_subtype','idx_entries_kind','idx_entries_kind_created',
                           'idx_translation_log_original','idx_translation_log_vocab',
                           'idx_entries_source_app');
            """));
        int count = 2 + (version >= 2 ? 1 : 0) + (version >= 7 ? 1 : 0) + (version >= 10 ? 1 : 0);
        Assert.Equal(count, store.Count());
        var original = store.Get(1)!;
        Assert.Equal("会议记录 1042", original.Text);
        Assert.Equal("fixture", original.SourceApp);
        Assert.Equal(DateTimeOffset.UnixEpoch, original.CreatedAt);
        Assert.Equal(1, Assert.Single(store.Search("会议记", 5)).Id);
        Assert.Equal(EntrySubtype.Email, store.Get(2)!.Subtype);
        Assert.Equal(version >= 3, original.IsPinned);
        if (version >= 3) Assert.Equal("工作", Assert.Single(original.Tags));
        if (version >= 4) Assert.Equal(new byte[] { 9, 8, 7 }, store.ApplicationIcon("fixture"));
        Assert.Equal(version >= 6 ? "<b>1042</b>" : null, original.Html);
        Assert.Equal(version >= 6 ? @"{\rtf1 1042}" : null, original.Rtf);
        if (version >= 7) Assert.Equal("fixture.txt", Assert.Single(store.Get(4)!.Files));
        Assert.Equal(version >= 8, original.Favorite);
        Assert.Equal(version >= 8 ? "沿用备注" : null, original.Note);
        Assert.Equal(version >= 9 ? "项目甲" : null, store.GroupOf(original)?.Name);
        if (version >= 10)
        {
            var translated = store.Get(5)!;
            Assert.Equal(original.Id, translated.TranslatedFrom);
            Assert.Equal("Meeting notes 1042", translated.Text);
            Assert.Null(translated.Expression);
        }
        if (version >= 2)
        {
            var image = store.Get(3)!;
            Assert.Equal(EntryKind.Image, image.Kind);
            Assert.Equal((1, 1), PngSize.Read(image.ThumbnailPng!));
            Assert.Equal(version >= 11 ? (640, 360) : (1, 1), (image.ImageWidth, image.ImageHeight));
            var expected = reopened ? "重开后图像索引" : version >= 17 ? "截图内容 712" : null;
            Assert.Equal(expected, image.OcrText);
            if (expected is not null) Assert.Equal(image.Id, Assert.Single(store.Search(expected[..3], 5)).Id);
            if (reopened) Assert.Empty(store.Search("截图内", 5));
        }
        if (version < 15) Assert.Empty(store.TranslationLog());
        else
        {
            var log = Assert.Single(store.TranslationLog());
            Assert.Equal("example", log.Original);
            Assert.Equal("例子", log.Translated);
            Assert.Equal(version >= 16 ? "example" : null, log.Word?.Headword);
        }
    }

    // Keep discovery independent of the map: losing a sample must fail the
    // suite, not silently reduce the number of discovered tests.
    private static readonly string[] Stable =
    [
        "0.9.0", "0.9.1", "0.10.0", "0.10.1", "0.11.0", "0.12.0", "0.13.0", "0.14.0",
        "0.15.0", "0.16.0", "0.16.1", "0.17.0", "0.17.1", "0.17.2", "0.17.3", "0.17.4",
        "0.17.5", "0.18.0", "0.18.1", "0.18.2", "0.18.3", "0.18.4", "0.18.5",
    ];

    public static IEnumerable<object[]> Releases => Stable.Select(version => new object[] { version });

    private static readonly Lazy<Dictionary<string, string>> SettingsFiles = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Fixtures, "settings-map.json")))!);

    [Theory]
    [InlineData("0.9.0")]
    [InlineData("0.10.0")]
    [InlineData("0.13.0")]
    public void Historical_provider_layouts_preserve_the_owner_and_protect_the_next_save(string release)
    {
        // Only vary fields that actually existed in this writer. No network,
        // user settings, real credentials or system protector participate.
        const string owner = "https://fixture.invalid";
        const string other = "https://other.invalid";
        const string marker = "synthetic-upgrade-marker";
        var input = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, SettingsFiles.Value[release])))!.AsObject();
        input["BackendBaseUrl"] = release == "0.10.0" ? other : owner;
        input["BackendModel"] = "fixture-model";
        if (release == "0.13.0")
        {
            Assert.False(input.ContainsKey("BackendApiKey"));
            input["SavedProviders"]!.AsArray().Add(new JsonObject
            {
                ["Origin"] = owner, ["BaseUrl"] = owner, ["Model"] = "fixture-model",
                ["PresetId"] = "", ["ApiKey"] = marker,
            });
        }
        else
        {
            Assert.True(input.ContainsKey("BackendApiKey"));
            Assert.Equal(release == "0.10.0", input.ContainsKey("BackendApiKeyOrigin"));
            if (release == "0.10.0") input["BackendApiKeyOrigin"] = owner;
            input["BackendApiKey"] = marker;
        }
        File.WriteAllText(Settings, input.ToJsonString());
        var previous = AppSettings.SecretProtector;
        try
        {
            AppSettings.SecretProtector = new FakeProtector();
            var first = SettingsStore.Load(Settings).Store;
            Assert.Equal(marker, first.Current.KeyFor(owner));
            Assert.Empty(first.Current.KeyFor(other));
            first.Update(s => s with { RecordFiles = false }, Settings);
            Assert.DoesNotContain(marker, File.ReadAllText(Settings));
            var reloaded = SettingsStore.Load(Settings).Store.Current;
            Assert.Equal(marker, reloaded.KeyFor(owner));
            Assert.Empty(reloaded.KeyFor(other));
            Assert.Single(reloaded.SavedProviders);
        }
        finally { AppSettings.SecretProtector = previous; }
    }

    [Fact]
    public void Current_settings_contract_is_the_last_release_plus_the_reviewed_delta()
    {
        var map = SettingsFiles.Value;
        Assert.Equal(Stable.Order(), map.Keys.Order());
        var baseline = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, map[Stable[^1]])))!.AsObject();
        var delta = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, "settings-current.delta.json")))!.AsObject();
        foreach (var (name, value) in delta) baseline[name] = value?.DeepClone();
        // Also catch newly introduced nullable fields which a default save
        // would omit. The two legacy properties are intentionally read-only
        // on disk and are never emitted by AppSettings.Save.
        var fields = JsonSerializerOptions.Default.GetTypeInfo(typeof(AppSettings)).Properties
            .Where(p => p.Set is not null && p.Name is not (nameof(AppSettings.BackendApiKey) or nameof(AppSettings.BackendApiKeyOrigin)))
            .Select(p => p.Name);
        Assert.Equal(baseline.Select(p => p.Key).Order(), fields.Order());
        Assert.True(AppSettings.TryParse(baseline.ToJsonString(), out var settings));
        Assert.Equal("fixture-old", settings.ActiveLibrary?.Directory);
        Assert.Equal("fixture-new", settings.PendingLibrary?.Directory);
        settings.Save(Settings);
        var serialized = JsonNode.Parse(File.ReadAllText(Settings))!.AsObject();
        Assert.Equal(baseline.Select(p => p.Key).Order(), serialized.Select(p => p.Key).Order());
        foreach (var (name, value) in baseline)
            Assert.True(JsonNode.DeepEquals(value, serialized[name]), $"Update the compatibility fixture for {name}");
    }

    [Theory]
    [MemberData(nameof(Releases))]
    public void Published_settings_survive_loading_saving_and_reloading(string release)
    {
        var version = Version.Parse(release);
        var source = File.ReadAllText(Path.Combine(Fixtures, SettingsFiles.Value[release]));
        File.WriteAllText(Settings, source);
        var first = SettingsStore.Load(Settings);
        Assert.False(first.Unavailable);
        Assert.Null(first.QuarantinedPath);
        Assert.Equal(source, File.ReadAllText(Settings));
        Check(first.Store.Current);
        first.Store.Update(s => s with { SourceLanguage = "German" }, Settings);
        var second = SettingsStore.Load(Settings);
        Assert.False(second.Unavailable);
        Assert.Null(second.QuarantinedPath);
        Assert.Equal("German", second.Store.Current.SourceLanguage);
        Check(second.Store.Current);

        void Check(AppSettings value)
        {
            Assert.Equal("French", value.TargetLanguage);
            Assert.Equal(AppTheme.Dark, value.Theme);
            Assert.Equal(TranslationBackendKind.OwnKey, value.TranslationBackend);
            Assert.Equal("Ctrl+Alt+9", value.QuickBarHotkey);
            Assert.Equal(version.Minor >= 17 ? "Win+Alt+Z" : "Ctrl+Shift+Z", value.CaptureHotkey);
            Assert.Equal(version.Minor >= 17 ? "Win+Alt+Q" : "Alt+Q", value.ReverseInputHotkey);
            Assert.Equal(version.Minor >= 12 ? ContentFontSize.Large : ContentFontSize.Standard, value.ContentFontSize);
            Assert.Equal(version.Minor >= 13, value.BarPinned);
            Assert.Equal(version >= new Version(0, 17, 4), value.BarEdgeDock);
            Assert.Equal(version.Minor < 18, value.HardwareAcceleration);
            Assert.Equal(7, value.ImageRetentionDays);
            Assert.Equal(version.Minor >= 17 ? 90 : 0, value.HistoryRetentionDays);
            Assert.False(value.RecordImages);
            Assert.Equal("", value.DataDirectoryOverride);
            Assert.Null(value.ActiveLibrary);
            Assert.Null(value.PendingLibrary);
        }
    }
}
