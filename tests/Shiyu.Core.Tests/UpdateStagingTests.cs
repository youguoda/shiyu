using System.IO.Compression;
using System.Security.Cryptography;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>A disposable empty directory, for the file-shaped tests.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "shiyu-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Path, recursive: true);
        }
        catch (IOException) { }
    }
}

public class UpdateStagingTests
{
    [Fact]
    public void Applying_then_starting_cleans_only_the_matching_update_artifacts()
    {
        using var directory = new TempDirectory();
        var data = directory.Path;
        var updates = UpdateStaging.Root(data);
        var installer = UpdateStaging.InstallerPath(data);
        var staged = UpdateStaging.StagedDirectory(data);
        var backup = Directory.CreateDirectory(Path.Combine(updates, "backup")).FullName;
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "app.txt"), "new");
        File.WriteAllText(Path.Combine(backup, "app.txt"), "old");
        File.WriteAllText(installer, "complete");
        File.WriteAllText(installer + ".partial", "interrupted");
        File.WriteAllText(UpdateStaging.PendingPath(data), "0.18.5\nrelease");
        var history = Path.Combine(data, "history.db");
        File.WriteAllText(history, "untouched");

        UpdateStaging.CleanAfterApply(data);
        Assert.False(File.Exists(installer));
        Assert.False(File.Exists(installer + ".partial"));
        Assert.Null(UpdateStaging.ReadPending(data));
        Assert.False(Directory.Exists(backup));
        Assert.True(File.Exists(Path.Combine(staged, "app.txt")));
        UpdateStaging.CleanStagedIfIdle(data);
        UpdateStaging.CleanStagedIfIdle(data);
        Assert.False(Directory.Exists(staged));
        Assert.Equal("untouched", File.ReadAllText(history));
    }

    [Fact]
    public void Subsequent_extraction_replaces_a_partial_staging_tree()
    {
        using var directory = new TempDirectory();
        var data = directory.Path;
        var staged = Directory.CreateDirectory(UpdateStaging.StagedDirectory(data)).FullName;
        var obsolete = Path.Combine(staged, "obsolete.txt");
        File.WriteAllText(obsolete, "incomplete");
        var path = UpdateStaging.InstallerPath(data);
        File.WriteAllBytes(path, ZipWithApp());
        UpdateStaging.Extract(path, staged);
        Assert.False(File.Exists(obsolete));
        Assert.Equal("new exe", File.ReadAllText(Path.Combine(staged, "Shiyu.App.exe")));
        UpdateStaging.TryReset(data);
        Assert.False(Directory.Exists(UpdateStaging.Root(data)));
        Assert.False(UpdateStaging.VerifyInstaller(path, 0, null).Ok);
    }

    private static byte[] ZipWithApp(Action<ZipArchive>? extra = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("Shiyu.App.exe");
            using (var writer = new StreamWriter(entry.Open()))
            {
                writer.Write("new exe");
            }

            extra?.Invoke(zip);
        }

        return stream.ToArray();
    }

    [Fact]
    public void A_verified_installer_passes_size_hash_and_content_checks()
    {
        using var directory = new TempDirectory();
        var bytes = ZipWithApp();
        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var (ok, error) = UpdateStaging.VerifyInstaller(path, bytes.Length, hash);

        Assert.True(ok, error);

        // And the checksum asset is optional, not mandatory.
        var (okBlind, _) = UpdateStaging.VerifyInstaller(path, bytes.Length, null);
        Assert.True(okBlind);
    }

    [Fact]
    public void A_size_mismatch_is_rejected_with_something_to_say()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, ZipWithApp());

        var (ok, error) = UpdateStaging.VerifyInstaller(path, expectedSize: 1, expectedSha256Hex: null);

        Assert.False(ok);
        Assert.Contains("大小", error);
    }

    [Fact]
    public void A_hash_mismatch_is_rejected()
    {
        using var directory = new TempDirectory();
        var bytes = ZipWithApp();
        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, bytes);

        var (ok, error) = UpdateStaging.VerifyInstaller(path, bytes.Length, "deadbeef");

        Assert.False(ok);
        Assert.Contains("SHA256", error);
    }

    [Fact]
    public void Truncated_installer_bytes_are_rejected()
    {
        using var directory = new TempDirectory();
        var bytes = ZipWithApp()[..^10];
        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, bytes);

        var (ok, error) = UpdateStaging.VerifyInstaller(path, bytes.Length, null);

        Assert.False(ok);
    }

    [Fact]
    public void A_zip_without_the_application_is_not_an_installer()
    {
        using var directory = new TempDirectory();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("readme.txt");
        }

        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, stream.ToArray());

        var (ok, error) = UpdateStaging.VerifyInstaller(path, (int)stream.Length, null);

        Assert.False(ok);
        Assert.Contains("Shiyu.App.exe", error);
    }

    [Theory]
    [InlineData("app/Shiyu.App.exe", "nested")]
    [InlineData("Shiyu.App.exe", "")]
    public void An_unlaunchable_package_cannot_be_marked_ready(string name, string body)
    {
        using var area = new TempDirectory();
        var path = Path.Combine(area.Path, "package.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var target = zip.CreateEntry(name).Open();
            target.Write(System.Text.Encoding.UTF8.GetBytes(body));
        }
        var result = UpdateStaging.VerifyInstaller(path, new FileInfo(path).Length, null);
        Assert.False(result.Ok);
        Assert.Contains("Shiyu.App.exe", result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_present_but_empty_checksum_is_not_an_absent_checksum(string checksum)
    {
        using var area = new TempDirectory();
        var bytes = ZipWithApp();
        var path = Path.Combine(area.Path, "package.zip");
        File.WriteAllBytes(path, bytes);
        Assert.False(UpdateStaging.VerifyInstaller(path, bytes.Length, checksum).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Download_cleanup_leaves_unrelated_files_in_a_moved_library(bool strict)
    {
        using var area = new TempDirectory();
        var root = Directory.CreateDirectory(UpdateStaging.Root(area.Path)).FullName;
        var other = Path.Combine(root, "personal.txt");
        File.WriteAllText(other, "not an update");
        var partial = UpdateStaging.InstallerPath(area.Path) + ".partial";
        File.WriteAllText(partial, "incomplete");
        if (strict) UpdateStaging.Reset(area.Path); else UpdateStaging.TryReset(area.Path);
        Assert.False(File.Exists(partial));
        Assert.Equal("not an update", File.ReadAllText(other));
    }

    [Fact]
    public void Pending_round_trips_and_resets_cleanly()
    {
        using var directory = new TempDirectory();
        var data = directory.Path;

        Assert.Null(UpdateStaging.ReadPending(data));

        UpdateStaging.WritePending(
            data,
            new ReleaseManifest(new UpdateVersion(1, 4, 2), "说明\n第二行", DateTimeOffset.Now, []));

        var pending = UpdateStaging.ReadPending(data);
        Assert.NotNull(pending);
        Assert.Equal("1.4.2", pending.Version);
        Assert.Contains("第二行", pending.Notes);

        UpdateStaging.Reset(data);
        Assert.Null(UpdateStaging.ReadPending(data));
        Assert.False(Directory.Exists(UpdateStaging.Root(data)));
    }

    [Fact]
    public void Extract_lands_the_whole_tree_in_a_clean_directory()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "installer.zip");
        File.WriteAllBytes(path, ZipWithApp(zip =>
            zip.CreateEntry("runtimes/win/lib/net9.0/dependency.dll")));

        var staged = Path.Combine(directory.Path, "staged");
        UpdateStaging.Extract(path, staged);

        Assert.True(File.Exists(Path.Combine(staged, "Shiyu.App.exe")));
        Assert.True(File.Exists(Path.Combine(staged, "runtimes/win/lib/net9.0/dependency.dll")));
    }
}
