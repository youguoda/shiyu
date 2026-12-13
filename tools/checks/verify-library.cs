#:project ../../src/Shiyu.Core/Shiyu.Core.csproj
#:property PublishAot=false
#:property NuGetAudit=false

// dotnet run --file tools/checks/verify-library.cs
// Run from the repository root. Build the pinned 0.18.5 sources from local
// Git objects and cached packages. Never open an installed app or user DB.
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Loader;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiyu.Core;

const string baseline = "2032689b06e9bcd0ae952d163fc548af442d2bf7";
var scratch = Directory.CreateTempSubdirectory("shiyu-library-check-");
string PathIn(string name) => Path.Combine(scratch.FullName, name);
SettingsStore ReadSettings(string name = "settings.json")
    => SettingsStore.ReadForStartup(PathIn(name), requireExisting: true).Store
        ?? throw new InvalidDataException("Expected a readable fixture, never fallback settings.");
// The cross-version fixture never swaps devices. Physical file IDs are
// tested separately by LibraryFileIdTests and the Windows location probe.
string FixtureId(string path) => Path.GetRelativePath(scratch.FullName, path);
static byte[] Password() => Encoding.Unicode.GetBytes("isolated-fixture");
static void Require(bool passed, string check)
{
    if (!passed) throw new InvalidDataException(check);
    Console.WriteLine($"PASS {check}");
}
static void Run(string file, params string[] arguments)
{
    var start = new ProcessStartInfo(file) { UseShellExecute = false };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException(file);
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{file} failed: {process.ExitCode}");
}

try
{
    Run("git", "archive", "--format=zip", "-o", PathIn("baseline.zip"), baseline, "src/Shiyu.Core");
    ZipFile.ExtractToDirectory(PathIn("baseline.zip"), scratch.FullName);
    var local = Directory.CreateDirectory(PathIn("offline")).FullName;
    Run("dotnet", "build", PathIn("src/Shiyu.Core/Shiyu.Core.csproj"), "-c", "Release", "-v:q",
        "--source", local, "-p:NuGetAudit=false", "-o", PathIn("old"));
    var context = new AssemblyLoadContext("0.18.5", isCollectible: true);
    using var file = File.OpenRead(PathIn("old/Shiyu.Core.dll"));
    var old = context.LoadFromStream(file);
    var open = old.GetType("Shiyu.Core.EntryStore", true)!.GetMethod("Open")!;
    var archive = old.GetType("Shiyu.Core.BackupArchive", true)!;
    var settingsType = old.GetType("Shiyu.Core.AppSettings", true)!;
    var db = PathIn("legacy/history.db");
    var images = Directory.CreateDirectory(PathIn("images")).FullName;
    var at = DateTimeOffset.UnixEpoch;
    long originalId, translationId;
    using (var instance = (IDisposable)open.Invoke(null, [db])!)
    {
        dynamic legacy = instance;
        originalId = legacy.Append("original", "fixture", at).Id;
        translationId = legacy.AppendTranslation("translated", "Shiyu", at.AddSeconds(1), originalId).Id;
        legacy.SetFavorite(translationId, true);
        legacy.SetNote(translationId, "preserve");
        var settings = Activator.CreateInstance(settingsType)!;
        settingsType.GetProperty("DataDirectoryOverride")!.SetValue(settings, PathIn("legacy"));
        var kind = old.GetType("Shiyu.Core.ExclusionRuleKind", true)!;
        var rule = old.GetType("Shiyu.Core.StoredExclusionRule", true)!;
        var rules = Array.CreateInstance(rule, 2);
        rules.SetValue(Activator.CreateInstance(rule, Enum.Parse(kind, "SourceApp"), "fixture-editor"), 0);
        rules.SetValue(Activator.CreateInstance(rule, Enum.Parse(kind, "ContentPattern"), "^fixture-only:"), 1);
        settingsType.GetProperty("ExclusionRules")!.SetValue(settings, rules);
        settingsType.GetMethod("Save")!.Invoke(settings, [PathIn("legacy-settings.json")]);
        var loaded = ReadSettings("legacy-settings.json").Current;
        var policy = loaded.BuildExclusionPolicy();
        Require(DataLocation.Same(loaded.DataDirectoryOverride, PathIn("legacy"))
            && policy.Excludes(new("ordinary", "fixture-editor", false))
            && policy.Excludes(new("fixture-only: result", "other", false))
            && !policy.Excludes(new("ordinary", "other", false)),
            "0.18.5 settings -> current: real writer, location and both exclusion kinds");
        var json = settingsType.GetMethod("ToBackupJson")!.Invoke(settings, [false]);
        archive.GetMethod("Export")!.Invoke(null, [PathIn("old.bk"), instance, images, json, Password(), null]);
    }
    // Simulate the previous process exiting: a pooled SQLite connection
    // otherwise holds the WAL and a Windows handle after disposing the store.
    SqliteConnection.ClearAllPools();
    var priorBytes = File.ReadAllBytes(db);
    Require(DataLocation.CheckTarget(PathIn("legacy")) is null && File.ReadAllBytes(db).SequenceEqual(priorBytes),
        "current location check recognizes an actual 0.18.5 library without upgrading its DB file");
    var localFolder = PathIn("local");
    using (var fresh = EntryStore.Open(Path.Combine(localFolder, "history.db")))
    {
        var imported = BackupArchive.Import(PathIn("old.bk"), fresh, images, true, Password());
        if (!AppSettings.TryParse(imported.SettingsJson!, out var legacySettings)
            || !DataLocation.Same(legacySettings.DataDirectoryOverride, PathIn("legacy")))
            throw new InvalidDataException("Expected a legacy backup with a different library path.");
        var localSettings = new SettingsStore(new AppSettings { DataDirectoryOverride = localFolder });
        localSettings.Update(legacySettings.ForRestoreOn, PathIn("settings.json"));
        Require(fresh.Count() == 2 && fresh.Recent(3).All(row => row.Expression is null),
            "0.18.5 encrypted archive -> current: no inferred pairs");
    }
    var state = ReadSettings();
    var reloaded = state.Current;
    Require(reloaded.ExclusionRules.SequenceEqual(ReadSettings("legacy-settings.json").Current.ExclusionRules),
        "0.18.5 encrypted archive -> current: exclusions survive restore and restart");
    Require(DataLocation.Same(reloaded.DataDirectoryOverride, localFolder),
        "legacy restore keeps the local data folder after reloading settings");
    using (var reopened = new LibraryStartup(state, PathIn("settings.json"), FixtureId).Open().Store!)
        Require(reopened.Count() == 2 && reopened.MostRecent()?.Note == "preserve",
            "reopening the retained local library finds the imported rows");
    var plan = LibraryStartup.PrepareSwitch(localFolder, PathIn("legacy"), scratch.FullName, FixtureId);
    Require(plan.Change is not null && plan.Error is null && File.ReadAllBytes(db).SequenceEqual(priorBytes),
        "confirming a switch to the 0.18.5 library leaves its bytes intact");
    state.Update(s => plan.Change!.ApplyTo(s, scratch.FullName), PathIn("settings.json"));
    var startup = new LibraryStartup(ReadSettings(), PathIn("settings.json"), FixtureId);
    using (var current = startup.Open().Store!)
    {
        Require(ReadSettings().Current is { PendingLibrary: null, ActiveLibrary.DatabaseId: not null },
            "guarded restart commits the switch only after the old library is open");
        dynamic previousSettings = settingsType.GetMethod("Load")!.Invoke(null, [PathIn("settings.json")])!;
        Require(DataLocation.Same((string)previousSettings.DataDirectoryOverride, PathIn("legacy"))
            && previousSettings.ExclusionRules.Count == 2
            && previousSettings.ExclusionRules[0].Value == "fixture-editor"
            && previousSettings.ExclusionRules[1].Value == "^fixture-only:",
            "current settings -> 0.18.5: legacy path and exclusions remain readable");
        var book = new ExpressionBook(current, () => new ExclusionPolicy(), TimeProvider.System);
        Require(current.Count() == 2 && current.Get(translationId)?.TranslatedFrom == originalId
            && book.Lookup("").Count == 0, "0.18.5 DB -> current: original link intact, no inferred pairs");
        Require(book.Save("original", "translated", "fixture", isTerm: true) == ExpressionSave.Saved
            && book.Lookup("original").Single().Id == translationId && current.Count() == 2,
            "explicit opt-in promotes the linked translation in place");
        BackupArchive.Export(PathIn("new.bk"), current, images, "{}", Password());
    }
    using (var instance = (IDisposable)open.Invoke(null, [PathIn("from-current.db")])!)
    {
        archive.GetMethod("Import")!.Invoke(null, [PathIn("new.bk"), instance, images, true, Password(), null]);
        dynamic older = instance;
        dynamic restored = older.MostRecent();
        Require(older.Count() == 2 && restored.Text == "translated" && restored.Favorite && restored.Note == "preserve",
            "current encrypted archive -> 0.18.5: ordinary text, note and favorite (no old-client pair support)");
    }
    using (var instance = (IDisposable)open.Invoke(null, [db])!)
    {
        dynamic legacy = instance;
        Require(legacy.Get(translationId).TranslatedFrom == originalId, "current DB -> 0.18.5: existing link is readable");
        legacy.SetNote(translationId, "old-client edit");
        legacy.Append("new legacy row", "fixture", at.AddMinutes(1));
    }
    SqliteConnection.ClearAllPools();
    using (var current = new LibraryStartup(ReadSettings(),
               PathIn("settings.json"), FixtureId).Open().Store!)
    {
        var restored = current.Get(translationId);
        Require(current.Count() == 3 && restored?.Note == "old-client edit" && restored.TranslatedFrom == originalId
            && restored.Expression is { Original: "original", IsTerm: true } && current.MostRecent()?.Expression is null,
            "open again after 0.18.5 writes: pair metadata and unrelated new row intact");
    }
    context.Unload();
}
finally
{
    SqliteConnection.ClearAllPools();
    scratch.Delete(recursive: true);
}
