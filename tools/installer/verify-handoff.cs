#:project ../../src/Shiyu.Core/Shiyu.Core.csproj
#:property PublishAot=false

// Windows, .NET 10. Run from the repository root after solution restore:
// dotnet run --file tools/installer/verify-handoff.cs
// No caller-provided binaries, paths, keys or URLs. Only this checkout's two
// newly built Debug copies may be started; nothing installed is used.
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiyu.Core;

if (!OperatingSystem.IsWindows() || args.Length != 0 || !File.Exists("src/Shiyu.App/Shiyu.App.csproj"))
    throw new ArgumentException("Run from the Windows repository root with no arguments.");
const string oldVersion = "0.0.1-drill";
const string newVersion = "0.0.2-drill";
var scratch = Directory.CreateTempSubdirectory("shiyu handoff ");
var install = Path.Combine(scratch.FullName, "old install");
var candidate = Path.Combine(scratch.FullName, "new build");
var data = Path.Combine(scratch.FullName, "test library");
var staged = UpdateStaging.StagedDirectory(data);
var backup = Path.Combine(UpdateStaging.Root(data), "backup");
var snapshots = new HashSet<int>();
var finished = false;
try
{
    Build(install, oldVersion);
    Build(candidate, newVersion);
    Run("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
        "tools/probes/seed.ps1", "-DataDir", data, "-AppBin", install);
    // A *late* lock: the executable, its dependencies and a new file have
    // already changed when the refusal occurs.
    var locked = Path.Combine(install, "zz-last.txt");
    File.WriteAllText(locked, "old");
    File.WriteAllText(Path.Combine(candidate, "zz-last.txt"), "new");
    Directory.CreateDirectory(Path.Combine(candidate, "additional"));
    File.WriteAllText(Path.Combine(candidate, "additional", "new.txt"), "added");
    var original = Tree(install);
    var expected = Tree(candidate);
    using var source = new LocalFeed(candidate, newVersion);
    using var client = new HttpClient(source);
    var updates = new UpdateOrchestrator(client, data, publicKeyPem: source.PublicKey);
    string? digest = null, settings = null, images = null;
    foreach (var refuse in new[] { true, false })
    {
        using var old = Start(install);
        var before = await Snapshot(oldVersion, old.Id);
        digest ??= before.Digest;
        settings ??= Hash(Path.Combine(data, "settings.json"));
        images ??= Tree(Path.Combine(data, "images"));
        VerifyData(before);
        if (refuse)
        {
            foreach (var scenario in new[] { "missing", "wrong" })
            {
                source.Signature = scenario;
                var refused = await updates.CheckAsync();
                Require(refused.Release?.Version.Text == newVersion, "refusal manifest");
                var rejected = await updates.DownloadAsync(refused.Release!, null, CancellationToken.None);
                Require(!rejected.Ok && rejected.Error.Contains("签名") && !Directory.Exists(UpdateStaging.Root(data))
                    && !old.HasExited && Tree(install) == original, "signature: " + scenario);
                VerifyData(before);
                Console.WriteLine($"PASS {scenario} signature: old process live, no staging or changes");
            }
            source.Signature = "valid";
        }
        var check = await updates.CheckAsync();
        Require(check.Release?.Version.Text == newVersion && check.Release.IsNewerThan(UpdateVersion.Parse(oldVersion)!.Value),
            "manifest");
        var download = await updates.DownloadAsync(check.Release!, null, CancellationToken.None);
        Require(download.Ok && UpdateStaging.ReadPending(data)?.Version == newVersion && Tree(staged) == expected,
            $"staged tree: {download.Error}");
        Console.WriteLine("PASS signed ZIP, checksum, pending version and entire staged tree");

        using var handle = refuse ? File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        using var finalizer = Start(staged, "--finalize-update", old.Id.ToString(), install, backup, data);
        Require(!finalizer.WaitForExit(650) && !old.HasExited, "old process wait");
        Exit(old);
        Require(finalizer.WaitForExit(30000), "finalizer timeout");
        if (refuse)
        {
            Require(Tree(install) == original && !Directory.Exists(backup), "rollback tree");
            VerifyData(before);
            Require(finalizer.ExitCode == 1, $"rollback must not report success (exit {finalizer.ExitCode})");
            Console.WriteLine("PASS lock: rollback reported, exact old tree and data preserved");
        }
        else
        {
            Require(finalizer.ExitCode == 0, "apply failed");
            var after = await Snapshot(newVersion);
            using var restarted = Process.GetProcessById(after.Pid);
            Require(restarted.MainModule?.FileName == Path.Combine(install, "Shiyu.App.exe"), "restart path");
            VerifyData(after);
            Exit(restarted);
            Require(Tree(install) == expected && !Directory.Exists(backup) && !Directory.Exists(staged)
                && !File.Exists(UpdateStaging.InstallerPath(data)) && !File.Exists(UpdateStaging.PendingPath(data)), "cleanup");
            Console.WriteLine($"PASS real finalizer and restart {oldVersion} -> {after.Version}; 17 entries, 3 images and settings match");
        }
    }
    finished = true;

    void VerifyData(SnapshotRow row)
    {
        Require(row.Digest == digest && row.Count == 17 && row.Images == 3, "store content");
        Require(Hash(Path.Combine(data, "settings.json")) == settings, "settings changed");
        Require(Tree(Path.Combine(data, "images")) == images, "originals changed");
    }
}
finally
{
    // On failure the observing Debug process exits by itself after 45 s.
    // Keep the disposable evidence instead of killing an unverified process.
    if (finished) scratch.Delete(recursive: true);
    else Console.Error.WriteLine($"Isolated drill failed: {scratch.FullName}");
}

static void Require(bool ok, string reason)
{
    if (!ok) throw new InvalidDataException(reason);
}

static void Run(string command, params string[] arguments)
{
    var info = new ProcessStartInfo(command) { UseShellExecute = false };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    Require(process.WaitForExit(120000) && process.ExitCode == 0, command);
}

static void Build(string path, string version)
{
    Run("dotnet", "build", "src/Shiyu.App/Shiyu.App.csproj", "-c", "Debug", "--no-restore",
        "-o", path, "-p:Version=" + version, "-v:q");
    var dll = Path.Combine(path, "Shiyu.App.dll");
    Require(FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Split('+')[0] == version
        && Encoding.ASCII.GetString(File.ReadAllBytes(dll)).Contains("ProbeUpdateSnapshot"), "wrong build");
}

Process Start(string directory, params string[] arguments)
{
    var info = new ProcessStartInfo(Path.Combine(directory, "Shiyu.App.exe"))
        { UseShellExecute = false, WorkingDirectory = scratch.FullName };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("SHIYU_", StringComparison.OrdinalIgnoreCase)).ToArray())
        info.Environment.Remove(key);
    info.Environment["TEMP"] = info.Environment["TMP"] = scratch.FullName;
    info.Environment["SHIYU_DATA_DIR"] = data;
    info.Environment["SHIYU_PROBE_CMD"] = "update-snapshot";
    info.Environment["SHIYU_FAKE_BACKEND"] = "1";
    info.Environment["SHIYU_PROBE_CLIPBOARD"] = "0";
    return Process.Start(info)!;
}

async Task<SnapshotRow> Snapshot(string version, int? expectedPid = null)
{
    var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(20))
    {
        foreach (var file in Directory.EnumerateFiles(data, "snapshot-*.json"))
        {
            var row = JsonSerializer.Deserialize<SnapshotRow>(File.ReadAllText(file), JsonSerializerOptions.Web)!;
            if (!snapshots.Add(row.Pid)) continue;
            Require(row.Version == version && (expectedPid is null || expectedPid == row.Pid)
                && Path.TrimEndingDirectorySeparator(row.Folder) == install, "unexpected process or version");
            return row;
        }
        await Task.Delay(80);
    }
    throw new TimeoutException("No isolated restart evidence");
}

void Exit(Process process)
{
    // The restarted process was created by the finalizer. Keep its Windows
    // handle before signaling shutdown so ExitCode remains available.
    _ = process.SafeHandle;
    File.WriteAllText(Path.Combine(data, $"close-{process.Id}"), "exit");
    Require(process.WaitForExit(10000) && process.ExitCode == 0, "clean shutdown");
}

static string Hash(string file)
{
    using var stream = File.OpenRead(file);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static string Tree(string folder) => string.Join('\n', Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
    .Order(StringComparer.Ordinal).Select(path => $"{Path.GetRelativePath(folder, path)}:{(Directory.Exists(path) ? "dir" : Hash(path))}"));

record SnapshotRow(int Pid, string Version, string Folder, int Count, int Images, string Digest);

sealed class LocalFeed : HttpMessageHandler
{
    private readonly Dictionary<string, byte[]> _responses = [];
    public string PublicKey { get; }
    public string Signature { get; set; } = "valid";
    private readonly string _version;

    public LocalFeed(string candidate, string version)
    {
        _version = version;
        using var zip = new MemoryStream();
        ZipFile.CreateFromDirectory(candidate, zip, CompressionLevel.Fastest, includeBaseDirectory: false);
        var bytes = zip.ToArray();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        PublicKey = key.ExportSubjectPublicKeyInfoPem();
        var asset = UpdateChannel.Default.AssetName;
        _responses[asset] = bytes;
        _responses[asset + ".sig"] = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        _responses[asset + ".sha256"] = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes)) + "  " + asset);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var name = request.RequestUri!.Segments[^1];
        if (name == "latest")
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                tag_name = "v" + _version, body = "handoff fixture",
                assets = _responses.Where(kv => Signature != "missing" || !kv.Key.EndsWith(".sig"))
                    .Select(kv => new { name = kv.Key, size = kv.Value.Length, browser_download_url = "https://fixture.invalid/" + kv.Key }),
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(json) });
        }
        if (!_responses.TryGetValue(name, out var bytes))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (name.EndsWith(".sig") && Signature == "wrong")
        {
            bytes = bytes.ToArray();
            bytes[^1] ^= 1;
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
