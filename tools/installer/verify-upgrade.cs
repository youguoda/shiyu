#:project ../../src/Shiyu.Core/Shiyu.Core.csproj
#:property PublishAot=false

// dotnet run --file tools/installer/verify-upgrade.cs -- <verified-old.zip> <new-publish-dir>
// Exercise the real swap on a disposable copy. Never launch either app or touch an installed copy.
using System.Diagnostics;
using System.Security.Cryptography;
using Shiyu.Core;

if (args.Length != 2)
    throw new ArgumentException("Expected a verified previous release zip and a new self-contained publish directory.");

var oldZip = Path.GetFullPath(args[0]);
var candidate = Path.GetFullPath(args[1]);
var scratch = Directory.CreateTempSubdirectory("shiyu-upgrade-");
var install = Path.Combine(scratch.FullName, "install");
var backup = Path.Combine(scratch.FullName, "rollback");
try
{
    UpdateStaging.Extract(oldZip, install);
    var oldVersion = VersionOf(install);
    var newVersion = VersionOf(candidate);
    if (newVersion.CompareTo(oldVersion) <= 0)
        throw new InvalidDataException($"Expected a newer build, got {oldVersion.Text} -> {newVersion.Text}.");

    var before = Fingerprint(install);
    var initialDirectories = Directories(install);
    var next = Fingerprint(candidate);
    foreach (var file in new[] { "Shiyu.App.exe", "Shiyu.App.dll", "Shiyu.App.runtimeconfig.json",
                                "coreclr.dll", "PresentationFramework.dll", "e_sqlite3.dll", "Assets/dictionary.db" })
    {
        if (!next.ContainsKey(file)) throw new InvalidDataException($"Missing from candidate: {file}");
    }

    ApplyOutcome Swap() => UpdateApply.Finalize(candidate, install, backup, null, _ => true);

    // Block writes to one file but allow the backup and comparison to read it.
    using (File.Open(Path.Combine(install, "Shiyu.App.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        if (Swap() != ApplyOutcome.RolledBack) throw new InvalidDataException("Expected rollback on a locked file.");
    }
    Verify(before, install);
    if (Fingerprint(install).Count != before.Count || !initialDirectories.SetEquals(Directories(install)))
        throw new InvalidDataException("Rollback left extra files or changed the directory tree.");
    Console.WriteLine($"Rollback verified: {before.Count} original files unchanged, same directory tree ({oldVersion.Text}).");

    if (Swap() != ApplyOutcome.Applied || Directory.Exists(backup))
        throw new InvalidDataException("Swap or backup cleanup failed.");
    Verify(next, install);
    Console.WriteLine($"Upgrade verified: {oldVersion.Text} -> {VersionOf(install).Text}, {next.Count} candidate files matched.");
}
finally
{
    scratch.Delete(recursive: true);
}

static UpdateVersion VersionOf(string folder) =>
    UpdateVersion.Parse(FileVersionInfo.GetVersionInfo(Path.Combine(folder, "Shiyu.App.dll")).ProductVersion)
        ?? throw new InvalidDataException("Invalid Shiyu.App version.");

static string Hash(string path)
{
    using var file = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(file));
}

static Dictionary<string, string> Fingerprint(string folder) =>
    Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(file => Path.GetRelativePath(folder, file).Replace('\\', '/'), Hash, StringComparer.OrdinalIgnoreCase);

static HashSet<string> Directories(string folder) =>
    Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories)
        .Select(dir => Path.GetRelativePath(folder, dir)).ToHashSet(StringComparer.OrdinalIgnoreCase);

static void Verify(Dictionary<string, string> expected, string folder)
{
    foreach (var (relative, hash) in expected)
        if (Hash(Path.Combine(folder, relative)) != hash)
            throw new InvalidDataException($"Content changed: {relative}");
}
