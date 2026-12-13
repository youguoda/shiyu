#:property PublishAot=false
#:property NuGetAudit=false

// G-17. Offline bookkeeping for docs/manual-test-v7.md, never a test runner
// or a release approval. Only "init" writes, and it never replaces a file.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var today = DateOnly.FromDateTime(DateTime.Today);
var paths = Enumerable.Range(1, 20).Select(i => $"R{i}").ToArray();
var cells = (from os in new[] { "w10-22h2", "w11-23h2", "w11-24h2" }
             from dpi in new[] { "100", "150", "mixed" }
             from theme in new[] { "light", "dark" }
             from ime in new[] { "ms", "sogou" }
             from text in new[] { "100", "150" }
             select $"{os}.{dpi}.{theme}.{ime}.{text}").ToArray();
var json = new JsonSerializerOptions
{
    AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    WriteIndented = true,
};

try
{
    return args switch
    {
        ["init", var number, var version, var commit, var package, var primary, var output]
            => Create(number, version, commit, package, primary, output),
        ["check", var file, var package] => Check(Read(file, package)),
        ["pair", var first, var a, var second, var b] => Pair(Read(first, a), Read(second, b)),
        ["quarter", var period, var directory] => Quarter(period, directory),
        _ => Invalid("usage: init NUMBER VERSION COMMIT PACKAGE PRIMARY OUTPUT.v7.json | check RECORD PACKAGE | pair PREVIOUS PACKAGE CURRENT PACKAGE | quarter YYYY-Qn DIRECTORY"),
    };
}
catch (InvalidDataException error) { return Invalid(error.Message); }
catch (JsonException) { return Invalid("malformed, missing, duplicate or unknown JSON fields"); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    // Neither local paths nor free-form observations belong in a build log.
    return Invalid($"record or package unavailable ({error.GetType().Name})");
}

static int Invalid(string why)
{
    Console.WriteLine($"INVALID: {why}");
    return 2;
}

static void Require(bool valid, string why)
{
    if (!valid) throw new InvalidDataException(why);
}

static string Hash(string file)
{
    using var input = File.OpenRead(file);
    Require(input.Length > 0, "empty package");
    return Convert.ToHexStringLower(SHA256.HashData(input));
}

int Create(string number, string version, string commit, string package, string primary, string output)
{
    Require(int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n), "invalid sequence number");
    Require(output.EndsWith(".v7.json", StringComparison.Ordinal), "use the .v7.json suffix");
    var report = new Report(7, n, version, commit, Hash(package), today, primary, "PENDING", "",
        paths.ToDictionary(id => id, _ => (Observation?)null),
        cells.ToDictionary(id => id, _ => (Observation?)null));
    Validate(report);
    var bytes = JsonSerializer.SerializeToUtf8Bytes(report, json);
    using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    stream.Write(bytes);
    Console.WriteLine($"Template only: {paths.Length} core paths, {cells.Length} environments, all NOT_RUN.");
    return 0;
}

Report Read(string file, string? package = null)
{
    using var input = File.OpenRead(file);
    var report = JsonSerializer.Deserialize<Report>(input, json) ?? throw new InvalidDataException("empty record");
    Validate(report);
    if (package != null) Require(report.Sha256 == Hash(package), "package hash mismatch");
    return report;
}

void Validate(Report r)
{
    static bool Placeholder(string text) => text.Trim().ToUpperInvariant() is
        "" or "-" or "TODO" or "TBD" or "N/A" or "PASS" or "FAIL" or "SKIP" or "NOT_RUN" or "待填" or "通过" or "未测";

    Require(r.Schema == 7 && r.Number > 0 && r.Created.Year >= 2026 && r.Created <= today, "invalid schema, number or creation date");
    Require(Regex.IsMatch(r.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[a-zA-Z0-9]+(?:[.-][a-zA-Z0-9]+)*)?\z")
        && Regex.IsMatch(r.Commit, @"\A[0-9a-f]{40}\z") && Regex.IsMatch(r.Sha256, @"\A[0-9a-f]{64}\z"), "invalid candidate identity");
    Require(r.Decision is "PENDING" or "ACCEPTED" or "REJECTED", "invalid manual decision");
    Require(r.DecisionNote.Length <= 300 && !r.DecisionNote.Any(char.IsControl)
        && (r.Decision != "REJECTED" || !Placeholder(r.DecisionNote)), "invalid or missing decision note");
    Require(paths.ToHashSet().SetEquals(r.Core.Keys) && cells.ToHashSet().SetEquals(r.Matrix.Keys)
        && r.Matrix.ContainsKey(r.Primary), "wrong path or environment set");
    Require(r.Primary.StartsWith("w11-", StringComparison.Ordinal), "use a supported Windows 11 primary environment");
    foreach (var (id, row) in r.Core.Concat(r.Matrix))
    {
        if (row == null) continue; // Explicit null means not attempted. A missing key is invalid.
        Require(row.Status is "PASS" or "FAIL" or "SKIP", $"{id}: unexpected status");
        Require(r.Created <= row.Day && row.Day <= today, $"{id}: day outside candidate lifetime");
        Require(Regex.IsMatch(row.Ref, @"\A[A-Za-z0-9][A-Za-z0-9._#-]{1,95}\z") && !Placeholder(row.Ref),
            $"{id}: missing or invalid evidence reference");
        Require(!Placeholder(row.Observed) && row.Observed.Length <= 300 && !row.Observed.Any(char.IsControl),
            $"{id}: record the outcome or reason");
        if (id.Contains(".mixed.", StringComparison.Ordinal) && row.Status == "PASS")
            Require(row.Displays is [var first, var second] && first != second
                && first is >= 100 and <= 500 && second is >= 100 and <= 500,
                $"{id}: record two different display scaling percentages");
    }
    UniqueReferences([r]);
}

static void UniqueReferences(IEnumerable<Report> reports)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var r in reports)
        foreach (var row in r.Core.Values.Concat(r.Matrix.Values))
            if (row != null) Require(seen.Add(row.Ref), "reused evidence reference");
}

static int Check(Report r)
{
    int passed = r.Core.Values.Count(row => row?.Status == "PASS");
    int environments = r.Matrix.Values.Count(row => row?.Status == "PASS");
    var primary = r.Matrix[r.Primary]?.Status ?? "NOT_RUN";
    Console.WriteLine($"L9 #{r.Number} {r.Version} {r.Sha256[..12]} core={passed}/20 matrix={environments}/72 primary={primary} decision={r.Decision}");
    var failed = r.Decision == "REJECTED";
    var incomplete = r.Decision == "PENDING" || primary != "PASS";
    foreach (var (id, row) in r.Core.Concat(r.Matrix))
    {
        if (row?.Status == "PASS" || (row == null && !r.Core.ContainsKey(id) && id != r.Primary)) continue;
        Console.WriteLine($"{id}:{row?.Status ?? "NOT_RUN"}");
        failed |= row?.Status == "FAIL";
        incomplete = true;
    }
    return failed ? 1 : incomplete ? 2 : 0;
}

static int Pair(Report a, Report b)
{
    UniqueReferences([a, b]);
    Require(b.Number - (long)a.Number == 1 && a.Commit != b.Commit && a.Sha256 != b.Sha256
        && a.Version != b.Version, "expected adjacent, distinct candidates");
    Require(a.Created <= b.Created && a.Core.Values.Append(a.Matrix[a.Primary]).All(row => row == null || row.Day <= b.Created),
        "overlapping or reversed core runs");
    int first = Check(a), second = Check(b);
    if (first == 1 || second == 1) return 1;
    if (first != 0 || second != 0) return 2;
    Console.WriteLine("PAIR: two complete L9 records only; verify the candidate register and other gates separately.");
    return 0;
}

int Quarter(string period, string directory)
{
    Require(Regex.IsMatch(period, @"\A[0-9]{4}-Q[1-4]\z"), "expected YYYY-Q1 through YYYY-Q4");
    var reports = Directory.EnumerateFiles(directory, "*.v7.json").Select(file => Read(file)).OrderBy(r => r.Number).ToArray();
    Require(reports.Length > 0 && reports.DistinctBy(r => r.Number).Count() == reports.Length
        && reports.DistinctBy(r => r.Sha256).Count() == reports.Length, "missing or duplicate candidate records");
    UniqueReferences(reports);
    var latest = new Dictionary<string, string>();
    foreach (var report in reports)
    {
        var confirmed = report.Decision == "ACCEPTED" && report.Matrix[report.Primary]?.Status == "PASS"
            && report.Core.Values.All(row => row?.Status == "PASS");
        foreach (var (cell, row) in report.Matrix)
        {
            if (row == null || $"{row.Day.Year}-Q{(row.Day.Month - 1) / 3 + 1}" != period) continue;
            // Newer candidates supersede older results on the same cell, even
            // on the same day. Not attempted does not erase an earlier run.
            latest[cell] = row.Status == "PASS" && !confirmed ? "UNCONFIRMED" : row.Status;
        }
    }
    var count = latest.Values.Count(state => state == "PASS");
    Console.WriteLine($"L9 {period} matrix={count}/{cells.Length} (dated records only, packages not rechecked)");
    foreach (var cell in cells.Where(cell => latest.GetValueOrDefault(cell) != "PASS"))
        Console.WriteLine($"{cell}:{latest.GetValueOrDefault(cell, "NOT_RUN")}");
    return latest.ContainsValue("FAIL") ? 1 : count == cells.Length ? 0 : 2;
}

sealed record Observation(string Status, DateOnly Day, string Ref, string Observed, int[]? Displays = null);
sealed record Report(int Schema, int Number, string Version, string Commit, string Sha256, DateOnly Created,
    string Primary, string Decision, string DecisionNote,
    Dictionary<string, Observation?> Core, Dictionary<string, Observation?> Matrix);
