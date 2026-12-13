using System.Globalization;
using System.Reflection;
using Shiyu.Core;

namespace Shiyu.App.Tests;

public sealed class SettingsBindingsTests
{
    // This is the expected editor -> setting contract, not a copy of the
    // getter. A reader and writer that swap two settings together must fail.
    private static readonly Dictionary<string, string> Toggles = new()
    {
        ["action.sound"] = nameof(AppSettings.ActionSound),
        ["look.lightweight"] = nameof(AppSettings.LightweightWhenHidden),
        ["look.hardware-acceleration"] = nameof(AppSettings.HardwareAcceleration),
        ["look.source-icons"] = nameof(AppSettings.ShowSourceIcons),
        ["bar.pinned"] = nameof(AppSettings.BarPinned),
        ["bar.edge-dock"] = nameof(AppSettings.BarEdgeDock),
        ["record.images"] = nameof(AppSettings.RecordImages),
        ["record.files"] = nameof(AppSettings.RecordFiles),
        ["winv.takeover"] = nameof(AppSettings.TakeOverWinV),
        ["translate.badge"] = nameof(AppSettings.TranslateBadge),
        ["hotkeys.selection-badge"] = nameof(AppSettings.SelectionBadge),
        ["bar.card-tooltips"] = nameof(AppSettings.BarCardTooltips),
        ["look.preview-on-hover"] = nameof(AppSettings.PreviewOnHover),
        ["translate.auto-copy"] = nameof(AppSettings.AutoCopyTranslation),
        ["translate.log"] = nameof(AppSettings.TranslationLogEnabled),
        ["store.protect"] = nameof(AppSettings.ProtectEntries),
        ["store.protect-favorites"] = nameof(AppSettings.ProtectFavorites),
        ["store.protect-pinned"] = nameof(AppSettings.ProtectPinned),
        ["store.auto-backup"] = nameof(AppSettings.AutoBackupEnabled),
        ["about.update-auto"] = nameof(AppSettings.UpdateAutoCheck),
    };

    private static readonly Dictionary<string, string> Numbers = new()
    {
        ["store.retention-days"] = nameof(AppSettings.ImageRetentionDays),
        ["store.auto-backup-keep"] = nameof(AppSettings.AutoBackupKeep),
        ["bar.text-lines"] = nameof(AppSettings.BarTextLines),
        ["bar.image-height"] = nameof(AppSettings.BarImageHeight),
        ["bar.file-count"] = nameof(AppSettings.BarFileCount),
        ["look.preview-hover"] = nameof(AppSettings.PreviewHoverDelayMs),
    };

    private static readonly Dictionary<string, string> Texts = new()
    {
        ["hotkey.capture"] = nameof(AppSettings.CaptureHotkey),
        ["hotkey.clipboard"] = nameof(AppSettings.ClipboardTranslateHotkey),
        ["hotkey.quickbar"] = nameof(AppSettings.QuickBarHotkey),
        ["hotkey.library"] = nameof(AppSettings.LibraryHotkey),
        ["hotkey.reverse"] = nameof(AppSettings.ReverseInputHotkey),
        ["service.target-language"] = nameof(AppSettings.TargetLanguage),
        ["service.source-language"] = nameof(AppSettings.SourceLanguage),
        ["service.preset"] = nameof(AppSettings.BackendPresetId),
        ["service.base-url"] = nameof(AppSettings.BackendBaseUrl),
        ["service.model"] = nameof(AppSettings.BackendModel),
    };

    private static readonly Dictionary<string, (string Property, object[] Values)> Segments = new()
    {
        ["theme"] = (nameof(AppSettings.Theme), [AppTheme.System, AppTheme.Light, AppTheme.Dark]),
        ["look.content-size"] = (nameof(AppSettings.ContentFontSize),
            [ContentFontSize.Smaller, ContentFontSize.Small, ContentFontSize.Standard, ContentFontSize.Large, ContentFontSize.Larger]),
        ["service.backend-kind"] = (nameof(AppSettings.TranslationBackend),
            [TranslationBackendKind.Free, TranslationBackendKind.OwnKey]),
        ["translate.log-retention"] = (nameof(AppSettings.TranslationLogRetentionDays), [7, 30, 90, 0]),
        ["store.history-retention"] = (nameof(AppSettings.HistoryRetentionDays), [7, 30, 90, 0]),
    };

    private static readonly string[] Specialized =
    [
        "store.start-with-windows", "store.directory", "store.usage", "store.backup", "store.auto-backup-target",
        "bar.actions", "record.text", "exclusions", "service.free-status", "service.api-key",
        "service.saved-providers", "translate.templates", "translate.log-clear", "translate.hotkey-ref",
        "hotkeys.cheatsheet", "hotkeys.reset", "about.brand", "about.version", "about.update-check",
        "about.onboarding", "about.logs", "about.privacy-note",
    ];

    private static IEnumerable<SettingsItem> Items =>
        SettingsSchema.Tree.SelectMany(page => page.Sections).SelectMany(section => section.Items);

    public static IEnumerable<object[]> AllIds => Items.Select(item => new object[] { item.Id });

    [Fact]
    public void Every_schema_row_has_exactly_one_owner()
    {
        var expected = Toggles.Keys.Concat(Numbers.Keys).Concat(Texts.Keys).Concat(Segments.Keys).Concat(Specialized);
        Assert.Equal(expected.Order(), Items.Select(item => item.Id).Order());
        Assert.Equal(Items.Count(), Items.DistinctBy(item => item.Id).Count());
    }

    [Theory]
    [MemberData(nameof(AllIds))]
    public void Each_editor_round_trips_its_own_field_or_defers_to_its_specialized_owner(string id)
    {
        var item = SettingsSchema.Find(id)!;
        var baseline = new AppSettings { BarPinned = true, DataDirectoryOverride = "fixture-directory" };
        var text = SettingsBindings.ReadText(id, baseline);
        var toggle = SettingsBindings.ReadToggle(id, baseline);
        var choice = SettingsBindings.ReadChoice(id, baseline);
        if (Toggles.TryGetValue(id, out var flag))
        {
            Assert.Equal(SettingsControl.Toggle, item.Control);
            Assert.Null(text);
            foreach (var enabled in new[] { false, true })
            {
                var state = new ItemState { Toggle = enabled, Text = enabled ? "1" : "0" };
                var changed = SettingsBindings.Apply(id, baseline, state.Text, 0);
                CheckOnly(baseline, changed, flag, enabled);
                Assert.Equal(enabled, SettingsBindings.ReadToggle(id, changed));
                Assert.Equal(toggle == enabled, SettingsBindings.IsUnchanged(id, baseline, state));
            }
            return;
        }
        Assert.Null(toggle);
        if (Segments.TryGetValue(id, out var segment))
        {
            Assert.Equal(SettingsControl.Segmented, item.Control);
            Assert.Null(text);
            Assert.Equal(segment.Values.Length, item.ChoiceList.Length);
            for (var i = 0; i < segment.Values.Length; i++)
            {
                var changed = SettingsBindings.Apply(id, baseline, "", i);
                CheckOnly(baseline, changed, segment.Property, segment.Values[i]);
                Assert.Equal(i, SettingsBindings.ReadChoice(id, changed));
                Assert.Equal(i == choice, SettingsBindings.IsUnchanged(id, baseline, new ItemState { Choice = i }));
            }
            return;
        }
        Assert.Equal(0, choice);
        if (Numbers.TryGetValue(id, out var number))
        {
            Assert.Equal(SettingsControl.Number, item.Control);
            foreach (var value in new[] { (int)item.Min, (int)item.Max })
            {
                var changed = SettingsBindings.Apply(id, baseline, value.ToString(), 0);
                CheckOnly(baseline, changed, number, value);
                Assert.Equal(value.ToString(), SettingsBindings.ReadText(id, changed));
                Assert.True(SettingsBindings.IsUnchanged(id, changed, new ItemState { Text = $" {value} " }));
            }
            return;
        }
        if (Texts.TryGetValue(id, out var field))
        {
            var value = item.Control switch
            {
                SettingsControl.Hotkey => "Ctrl+Alt+J",
                SettingsControl.Choice => "Japanese",
                _ when id == "service.base-url" => "https://example.invalid/v1",
                _ => "fixture",
            };
            var changed = SettingsBindings.Apply(id, baseline, value, 0);
            CheckOnly(baseline, changed, field, value);
            Assert.Equal(value, SettingsBindings.ReadText(id, changed));
            Assert.True(SettingsBindings.IsUnchanged(id, changed, new ItemState { Text = value }));
            Assert.False(SettingsBindings.IsUnchanged(id, baseline, new ItemState { Text = value }));
            return;
        }
        Assert.Contains(id, Specialized);
        switch (id)
        {
            case "store.start-with-windows":
                // The checkbox reads Windows separately. No registry calls here.
                Assert.False(SettingsBindings.IsUnchanged(id, baseline, new ItemState { Text = "1" }));
                Assert.False(SettingsBindings.Apply(id, baseline, "0", 0).StartWithWindows);
                return;
            case "exclusions":
                Assert.Equal("", text);
                return;
            case "bar.actions":
                Assert.Equal(baseline.BarActions, SettingsBindings.ParseBarActions(text!));
                return;
            case "service.api-key":
                Assert.Equal("", text);
                Assert.Same(baseline, SettingsBindings.Apply(id, baseline, "", 0));
                return;
            case "store.directory": Assert.Equal(baseline.DataDirectoryOverride, text); break;
            case "record.text": Assert.Equal("记录中", text); break;
            case "about.version":
                var version = typeof(SettingsBindings).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!;
                Assert.Equal("v" + version.InformationalVersion.Split('+')[0], text);
                break;
            default: Assert.Null(text); break;
        }
        // A link, readout, command row or unconfirmed directory cannot write through this path.
        Assert.Same(baseline, SettingsBindings.Apply(id, baseline, "ignored", 1));
    }

    private static void CheckOnly(AppSettings before, AppSettings after, string name, object expected)
    {
        var copy = before with { };
        typeof(AppSettings).GetProperty(name)!.SetValue(copy, expected);
        Assert.Equal(copy, after);
    }

    [Theory]
    [InlineData("Português (Brasil)")]
    [InlineData("繁體中文")]
    [InlineData("Italian")]
    public void Custom_languages_survive_display_selection_and_save(string custom)
    {
        Assert.Equal(custom, LanguageOptions.ToDisplay(custom));
        Assert.Equal(custom, LanguageOptions.ToValue(custom));
        var saved = SettingsBindings.Apply("service.target-language", new(), LanguageOptions.ToValue(custom), 0);
        Assert.Equal(custom, saved.TargetLanguage);
    }

    [Fact]
    public void Language_choices_and_auto_detection_match_the_schema()
    {
        var target = SettingsSchema.Find("service.target-language")!.ChoiceList;
        var source = SettingsSchema.Find("service.source-language")!.ChoiceList;
        Assert.Equal(new[] { LanguageOptions.AutoDetect }.Concat(target), source);
        foreach (var label in source)
            Assert.Equal(label, LanguageOptions.ToDisplay(LanguageOptions.ToValue(label)));
        Assert.Equal(LanguageOptions.AutoDetect, LanguageOptions.ToDisplay(null));
        Assert.Equal("英语", LanguageOptions.ToDisplay("english"));
        Assert.Null(SettingsBindings.Apply("service.source-language", new() { SourceLanguage = "French" }, "  ", 0).SourceLanguage);
    }

    [Theory]
    [InlineData("zh-CN", "Chinese")]
    [InlineData("en-GB", "English")]
    [InlineData("ja-JP", "Japanese")]
    [InlineData("ko-KR", "Korean")]
    [InlineData("ru-RU", "Russian")]
    [InlineData("fr-FR", "French")]
    [InlineData("de-DE", "German")]
    [InlineData("es-ES", "Spanish")]
    [InlineData("it-IT", null)]
    public void System_language_only_suggests_known_options(string culture, string? expected)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.Equal(expected, LanguageOptions.FromSystemUi());
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    [Fact]
    public void An_unedited_editor_does_not_revert_changes_from_another_window()
    {
        var baseline = new AppSettings { BarPinned = true, BarEdgeDock = true };
        var states = new Dictionary<string, ItemState>
        {
            ["bar.pinned"] = new() { Text = "1", Toggle = true },
            ["bar.edge-dock"] = new() { Text = "1", Toggle = true },
            ["theme"] = new() { Choice = (int)baseline.Theme },
            ["service.target-language"] = new() { Text = " Chinese " },
            ["record.images"] = new() { Text = "0" },
        };
        var latest = baseline.WithBarPinned(false) with { TargetLanguage = "French", Theme = AppTheme.Dark };
        var result = SettingsBindings.ChangedOnly(baseline, states)(latest);
        Assert.Equal(latest with { RecordImages = false }, result);
        var docked = SettingsBindings.Apply("bar.edge-dock", result, "1", 0);
        Assert.True(docked.BarPinned && docked.BarEdgeDock);
        Assert.False(SettingsBindings.Apply("bar.pinned", docked, "0", 0).BarEdgeDock);
    }

    [Fact]
    public void Rules_and_actions_preserve_priority_and_never_accept_an_empty_action_set()
    {
        var settings = SettingsBindings.Apply("exclusions", new(), " editor \r\n RE: ^local \nre: \n  other", 0);
        Assert.Equal(["editor", "re:^local", "other"], SettingsBindings.ReadText("exclusions", settings)!.Split(Environment.NewLine));
        var policy = settings.BuildExclusionPolicy();
        Assert.True(policy.Excludes(new("text", "editor", false)));
        Assert.True(policy.Excludes(new("local value", "test", false)));
        var updated = SettingsBindings.Apply("bar.actions", settings, " 置顶 ，复制、未知, , 复制", 0);
        Assert.Equal(["pin", "copy"], updated.BarActions);
        Assert.Same(updated, SettingsBindings.Apply("bar.actions", updated, " ,未知", 0));
    }

    [Fact]
    public void An_empty_credential_editor_keeps_the_value_and_never_displays_it()
    {
        var settings = new AppSettings { BackendBaseUrl = "https://fixture.invalid/v1", BackendModel = "fixture" };
        var stored = SettingsBindings.Apply("service.api-key", settings, "synthetic-marker", 0);
        Assert.True(stored.Backend.IsConfigured);
        Assert.Single(stored.SavedProviders);
        Assert.Equal("", SettingsBindings.ReadText("service.api-key", stored));
        Assert.Same(stored, SettingsBindings.Apply("service.api-key", stored, "", 0));
        var changed = SettingsBindings.Apply("service.base-url", stored, "https://other.invalid/v1", 0);
        Assert.False(changed.Backend.IsConfigured);
    }
}
