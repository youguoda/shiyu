using System.Text.Json;

namespace Shiyu.Core.Tests;

[Collection("settings-io")]
public sealed class SettingsIntegrityTests
{
    [Theory]
    [InlineData("BarActions")]
    [InlineData("ExclusionRules")]
    [InlineData("RelayClientId")]
    [InlineData("RelayEndpoint")]
    [InlineData("TargetLanguage")]
    [InlineData("BackendBaseUrl")]
    [InlineData("BackendModel")]
    [InlineData("BackendPresetId")]
    [InlineData("BackendApiKey")]
    [InlineData("BackendApiKeyOrigin")]
    [InlineData("AutoBackupFolder")]
    [InlineData("AutoBackupPassword")]
    [InlineData("QuickBarHotkey")]
    [InlineData("CaptureHotkey")]
    [InlineData("LibraryHotkey")]
    [InlineData("ClipboardTranslateHotkey")]
    [InlineData("ReverseInputHotkey")]
    [InlineData("DataDirectoryOverride")]
    public void An_explicit_null_is_not_a_missing_legacy_field(string name)
    {
        var json = $$"""{"{{name}}":null}""";
        Assert.False(AppSettings.TryParse(json, out var parsed));
        Assert.Null(parsed);
    }

    [Theory]
    [InlineData("""{"BarActions":["copy",null]}""")]
    [InlineData("""{"ExclusionRules":[null]}""")]
    [InlineData("""{"ExclusionRules":[{"Kind":0}]}""")]
    [InlineData("""{"ExclusionRules":[{"Kind":0,"Value":null}]}""")]
    [InlineData("""{"ExclusionRules":[{"Kind":1,"Value":"   "}]}""")]
    [InlineData("""{"ExclusionRules":[{"Kind":2,"Value":"fixture"}]}""")]
    [InlineData("""{"ExclusionRules":[{"Value":"fixture"}]}""")]
    [InlineData("""{"ExclusionRules":[{"Kind":0,"Value":"fixture"}],"ExclusionRules":[]}""")]
    [InlineData("""{"TranslationBackend":95}""")]
    [InlineData("""{"ContentFontSize":-9}""")]
    [InlineData("""{"Theme":77}""")]
    [InlineData("""{"BarWidth":1e400}""")]
    [InlineData("""{"ReverseMaxHeight":-1e400}""")]
    [InlineData("""{"ActiveLibrary":{"Directory":"old","FolderId":"dir","DatabaseId":null}}""")]
    [InlineData("""{"ActiveLibrary":{"Directory":null,"FolderId":"dir","DatabaseId":"db"}}""")]
    [InlineData("""{"ActiveLibrary":{"Directory":"old","DatabaseId":"db"}}""")]
    [InlineData("""{"PendingLibrary":{"Directory":"next","FolderId":"dir","DatabaseId":null}}""")]
    [InlineData("""{"ActiveLibrary":{"Directory":"old","FolderId":"dir","DatabaseId":"db"},"PendingLibrary":{"Directory":"next","FolderId":"target"}}""")]
    [InlineData("""{"ActiveLibrary":{"Directory":"old","FolderId":"dir","DatabaseId":"db"},"PendingLibrary":{"Directory":"next","FolderId":"target","DatabaseId":""}}""")]
    public void Inconsistent_settings_are_rejected_before_the_first_consumer(string json)
    {
        Assert.False(AppSettings.TryParse(json, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void Nullable_fields_and_tolerant_template_lists_do_not_invalidate_a_legacy_configuration()
    {
        const string json = """
            {"TargetLanguage":"French","SourceLanguage":null,"UnknownOption":null,
             "BarWidth":null,"PanelMaxHeight":null,"ReverseWidth":null,
             "DefaultPromptTemplateId":null,"ReverseInputTemplateId":null,
             "TemplateCycle":[null,"fixture"],"PromptTemplates":[null,{"Name":"incomplete"},
               {"Id":"fixture","Name":"usable","Prompt":"preserve this"}],
             "SavedProviders":[null,{}],
             "ExclusionRules":[{"Kind":0,"Value":"fixture-app"},{"Kind":1,"Value":"["}]}
            """;
        Assert.True(AppSettings.TryParse(json, out var settings));
        Assert.Equal("French", settings.TargetLanguage);
        Assert.Equal("Ctrl+Shift+Z", settings.CaptureHotkey);
        Assert.Empty(settings.SavedProviders);
        Assert.Equal("fixture", Assert.Single(PromptTemplates.Custom(settings)).Id);
        Assert.Equal("fixture", Assert.Single(PromptTemplates.Cycle(settings)).Id);
        Assert.Equal(PromptTemplates.Standard, PromptTemplates.ResolveDefault(settings));
        var policy = settings.BuildExclusionPolicy();
        Assert.True(policy.Excludes(new("text", "fixture-app", false)));
        Assert.Equal(1, policy.Check(new("text", "other", false)).InvalidPatterns);
    }

    [Fact]
    public void An_explicitly_confirmed_empty_target_and_nullable_source_language_still_round_trip()
    {
        var value = new AppSettings
        {
            ActiveLibrary = new("old", "dir", "db"),
            PendingLibrary = new("next", "target", null),
            DataDirectoryOverride = "next",
        };
        Assert.True(AppSettings.TryParse(JsonSerializer.Serialize(value), out var parsed));
        Assert.Equal(value.ActiveLibrary, parsed.ActiveLibrary);
        Assert.Equal(value.PendingLibrary, parsed.PendingLibrary);
        Assert.Null(parsed.SourceLanguage);
    }

    [Fact]
    public void A_bad_edit_cannot_become_the_next_startup_file_or_broadcast_to_the_recorder()
    {
        var root = Directory.CreateTempSubdirectory("shiyu-settings-edit-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            var initial = new AppSettings { ExclusionRules = [new(ExclusionRuleKind.SourceApp, "fixture")] };
            initial.Save(file);
            var original = File.ReadAllBytes(file);
            var store = new SettingsStore(initial);
            var changes = 0;
            store.Changed += _ => changes++;
            Assert.Throws<SettingsSaveException>(() =>
                store.Update(s => s with { ExclusionRules = [null!] }, file));
            Assert.Equal(0, changes);
            Assert.Same(initial, store.Current);
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.True(store.Current.BuildExclusionPolicy().Excludes(new("sample", "fixture", false)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalid_utf8_must_not_silently_change_an_excluded_app_name(bool bom)
    {
        var root = Directory.CreateTempSubdirectory("shiyu-settings-encoding-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            byte[] bytes = [.. (bom ? System.Text.Encoding.UTF8.GetPreamble() : Array.Empty<byte>()),
                .. "{\"ExclusionRules\":[{\"Kind\":0,\"Value\":\"fixture-"u8, 0xff, .. "\"}]}"u8];
            File.WriteAllBytes(file, bytes);
            var attempt = SettingsStore.ReadForStartup(file);
            Assert.True(attempt.InvalidContent);
            Assert.Null(attempt.Store);
            Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Startup_only_defaults_for_a_missing_file_and_rereads_the_repaired_file()
    {
        var root = Directory.CreateTempSubdirectory("shiyu-settings-retry-");
        try
        {
            var file = Path.Combine(root.FullName, "settings.json");
            Assert.NotNull(SettingsStore.ReadForStartup(file).Store);
            Assert.False(File.Exists(file));
            File.WriteAllText(file, """{"ExclusionRules":[null]}""");
            var bad = File.ReadAllBytes(file);
            for (var i = 0; i < 2; i++)
            {
                var invalid = SettingsStore.ReadForStartup(file);
                Assert.Null(invalid.Store);
                Assert.True(invalid.InvalidContent);
                Assert.Equal(bad, File.ReadAllBytes(file));
                Assert.Single(root.EnumerateFileSystemInfos());
            }
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var busy = SettingsStore.ReadForStartup(file);
                Assert.Null(busy.Store);
                Assert.False(busy.InvalidContent);
            }
            // A retry can land between renaming the damaged file and
            // copying its replacement. It must not create a new library.
            File.Move(file, file + ".old");
            Assert.Null(SettingsStore.ReadForStartup(file, requireExisting: true).Store);
            Assert.False(File.Exists(file));
            var settings = new AppSettings
            {
                DataDirectoryOverride = root.FullName,
                ExclusionRules = [new(ExclusionRuleKind.SourceApp, "fixture-app")],
            };
            File.WriteAllText(file, JsonSerializer.Serialize(settings), System.Text.Encoding.UTF8);
            var retry = SettingsStore.ReadForStartup(file, s => s with { TargetLanguage = "French" }, requireExisting: true);
            Assert.NotNull(retry.Store);
            var current = retry.Store.Current;
            Assert.Equal(root.FullName, current.DataDirectoryOverride);
            Assert.True(current.BuildExclusionPolicy().Excludes(new("text", "fixture-app", false)));
            Assert.Equal("French", current.TargetLanguage);
            Assert.Equal("Chinese", AppSettings.Load(file).TargetLanguage);
        }
        finally { root.Delete(true); }
    }
}
