#:property PublishAot=false
#:property NuGetAudit=false

// Run from the repository root. This is the offline fixture writer, NOT a
// prerequisite of dotnet test. Never run a historical app or read its settings.
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

if (args is not ["--write"] and not ["--check"])
    throw new ArgumentException("Pass --check to reproduce and compare, or --write to generate fixtures.");

// First writer for each schema. V1 predates PRAGMA user_version. In particular
// v16 was an intermediate commit, not the schema of release v0.16.
string[] schemas =
[
    "bf64388037fbc5a150bbc9498169a85dd70fab26",
    "7ad241227e50427135417bb3a0b04fd22838a671",
    "e0a85daedc546c1850318b2b93668c006abf3851",
    "6074b6b8b2a46a880d8828a96bb6e1e26307b6b7",
    "2bc1c60d4c9b15f54cdc00d3000b40ce4bdabc31",
    "afe5f8ad1e70f50139098c24543ba8d636557a6e",
    "8728481b610c6797be686befb5e8d5c737003bd3",
    "9c2a4592b322b02075d336cdd1a4714590b931d7",
    "9fab9cb7cceaba3945515cb95a62607011d0f26a",
    "1f075cd2cc2a92e462735812832dfba6b3e3a409",
    "e7eae4e59b4f61011dfca9388a068054817ab324",
    "787e7feffd26eb8e20ff84979ed21bb6aa93eed5",
    "f0a0de4e87a220b27ff32ac6213ada298f971ff4",
    "e5a3bf638e5c669ebdf3feb862f39cd5b7cad741",
    "e9d188fdf794d736041d7f6c2423652f0bea9805",
    "b461921657327f34f5a6e1ed8179ca3909a8b228",
    "15c10ec53e465f0b9b16292c466aed0f1f00547f",
];

// Pin peeled commits, not mutable tag names. Each serializer runs even if
// another release produces identical bytes; only the stored files are shared.
var releases = new Dictionary<string, string>
{
    ["0.9.0"]  = "a07523147bcfc7a41e9e29e91e8dd413e6315bd4",
    ["0.9.1"]  = "2d483750ea25fb9e45a3bd96f7e2cc1058ff9759",
    ["0.10.0"] = "5f440030c5e19cab6f4007b76496a9982f2fd623",
    ["0.10.1"] = "11e848eb4e133403063dc24c58a23d0d92d12c8d",
    ["0.11.0"] = "0acd01b48ca154684f032636a38c61a5bfe14433",
    ["0.12.0"] = "51d60c55d0e5b543b131db11e872f69b64a6a4ff",
    ["0.13.0"] = "3cb22636509ff67c6c2be2746ccdf32406b1c62f",
    ["0.14.0"] = "a50ce60586ae9537603420c2d05cb1e4e47e277d",
    ["0.15.0"] = "de5f96575ab388aad69b39db44c7f2af7275ed25",
    ["0.16.0"] = "22b3ff00d7ede40dee88850ba885d59d50599e29",
    ["0.16.1"] = "8eb1b90b74d368c611be8352c05b3e0f76579cb8",
    ["0.17.0"] = "54fb499419ab2c7e8b9e50bfef005bfa2736260a",
    ["0.17.1"] = "dc4d9124037907d88b41d6f1e782e3637b1e61b4",
    ["0.17.2"] = "30fbcb691b26a2af4abf14a8c1a4655c6648eeaa",
    ["0.17.3"] = "afcd1b118c9af34cc814c289baa10c8a3d5273b9",
    ["0.17.4"] = "6690a9b2eb50f92c579e4794a8513449e663bbe4",
    ["0.17.5"] = "02a45d90647900bd948411c403be9a4f988ebbe5",
    ["0.18.0"] = "9364bac9e6ebe58ce65949d797f7ad23cf8d7351",
    ["0.18.1"] = "be664b24ba996e417e242390a2bf6ea90243b06c",
    ["0.18.2"] = "96577ffff155f1d1b7e355078d4790a7a92cfb53",
    ["0.18.3"] = "6fc299d53af464e5cad4f2c01549201a2f54b64b",
    ["0.18.4"] = "2cfabca343fa60116ea5cb16e5a1410dd0a41968",
    ["0.18.5"] = "2032689b06e9bcd0ae952d163fc548af442d2bf7",
};

const string fixtures = "tests/Shiyu.Core.Tests/Fixtures/Upgrades";
var scratch = Directory.CreateTempSubdirectory("shiyu-upgrades-");
try
{
    var generated = new Dictionary<string, string>();
    for (int index = 0; index < schemas.Length; index++)
    {
        var version = index + 1;
        var database = Build(schemas[index], version);
        using var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.SmallestSize)) gz.Write(File.ReadAllBytes(database));
        generated[$"schema-{version:D2}.db.gz.b64"] = Convert.ToBase64String(buffer.ToArray(), Base64FormattingOptions.InsertLineBreaks);
        Console.WriteLine($"Generated schema {version} from {schemas[index][..9]}");
    }

    var map = new Dictionary<string, string>();
    var seen = new Dictionary<string, string>();
    foreach (var (release, revision) in releases)
    {
        var json = File.ReadAllText(Build(revision, 0)).ReplaceLineEndings("\n");
        if (!seen.TryGetValue(json, out var name))
        {
            name = $"settings-{release}.json";
            seen.Add(json, name);
            generated.Add(name, json);
        }
        map.Add(release, name);
        Console.WriteLine($"Generated settings {release} from {revision[..9]} -> {name}");
    }
    generated["settings-map.json"] = JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true });

    if (args[0] == "--write") Directory.CreateDirectory(fixtures);
    foreach (var (name, text) in generated)
    {
        var path = Path.Combine(fixtures, name);
        var expected = text.ReplaceLineEndings("\n").TrimEnd() + "\n";
        if (args[0] == "--write") File.WriteAllText(path, expected);
        else if (File.ReadAllText(path).ReplaceLineEndings("\n") != expected)
            throw new InvalidDataException($"Writer output differs: {name}");
    }
    Console.WriteLine($"PASS: {schemas.Length} schemas, {map.Count} stable releases, {seen.Count} distinct settings files ({args[0]})");
}
finally
{
    scratch.Delete(true);
}

string Build(string revision, int version)
{
    var dir = Directory.CreateDirectory(Path.Combine(scratch.FullName, revision)).FullName;
    var zip = Path.Combine(dir, "source.zip");
    Run("git", "archive", "--format=zip", "-o", zip, revision, "src/Shiyu.Core");
    ZipFile.ExtractToDirectory(zip, dir);
    var project = Path.Combine(dir, "src/Shiyu.Core/Shiyu.Core.csproj");
    // .NET 10 only. Retarget the disposable project, not its C# sources or
    // package versions. No installer, app, global settings or remote feed.
    var roles = version == 0 ? "SETTINGS" : string.Join(';', Enumerable.Range(1, version).Select(n => $"V{n}"));
    var xml = System.Xml.Linq.XDocument.Load(project);
    var properties = xml.Root!.Element("PropertyGroup")!;
    properties.SetElementValue("TargetFramework", "net10.0");
    properties.SetElementValue("OutputType", "Exe");
    properties.SetElementValue("DefineConstants", "$(DefineConstants);" + roles);
    xml.Save(project);
    File.Copy("tools/checks/upgrade-writer.cs.txt", Path.Combine(dir, "src/Shiyu.Core/Program.cs"));
    var packages = Directory.CreateDirectory(Path.Combine(dir, "offline")).FullName;
    Run("dotnet", "build", project, "-c", "Release", "-v:q", "--source", packages, "-p:NuGetAudit=false", "-o", Path.Combine(dir, "bin"));
    var output = Path.Combine(dir, version == 0 ? "settings.json" : "history.db");
    Run("dotnet", Path.Combine(dir, "bin/Shiyu.Core.dll"), output, version.ToString());
    return output;
}

static void Run(string command, params string[] args)
{
    var start = new ProcessStartInfo(command) { UseShellExecute = false };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{command} failed: {process.ExitCode}");
}
