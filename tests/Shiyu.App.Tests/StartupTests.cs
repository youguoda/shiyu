namespace Shiyu.App.Tests;

public sealed class StartupTests
{
    [Theory]
    [InlineData(true, true, true, 0)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, true, false, 1)]
    [InlineData(false, false, false, 0)]
    public void Only_a_changed_preference_or_moved_executable_needs_a_write(bool wanted, bool enabled,
        bool existingPathMatches, int writes)
    {
        const string path = @"C:\Fixture Folder\Shiyu.App.exe";
        var attempts = new List<(bool, string)>();
        var probes = 0;
        Assert.True(StartupPreference.Reconcile(wanted, path, enabled,
            p => { Assert.Equal(path, p); probes++; return existingPathMatches; },
            (on, p) => { attempts.Add((on, p)); return true; }));
        Assert.Equal(wanted && enabled ? 1 : 0, probes);
        Assert.Equal(writes, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal((wanted, path), attempt));
    }

    [Fact]
    public void An_unknown_process_path_cannot_replace_a_working_startup_entry()
    {
        var writes = 0;
        var success = StartupPreference.Reconcile(true, null, true, _ => false, (_, _) => { writes++; return true; });
        Assert.Equal(0, writes);
        Assert.False(success);
        Assert.False(StartupPreference.Reconcile(true, "fixture.exe", false, _ => false, (_, _) => false));
    }

    [Fact]
    public void The_cleanup_switch_is_not_accepted_with_any_other_argument()
    {
        Assert.True(UserDataCommand.Requested(["--remove-user-data"]));
        Assert.False(UserDataCommand.Requested([]));
        Assert.False(UserDataCommand.Requested(["--help"]));
        Assert.False(UserDataCommand.Requested(["--remove-user-data", "anything"]));
        Assert.False(UserDataCommand.Requested(["--other", "--remove-user-data"]));
    }

    [Fact]
    public void Cleanup_refuses_a_running_process_a_locked_file_or_an_invalid_document()
    {
        var root = Directory.CreateTempSubdirectory("shiyu-command-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            Assert.Equal(2, UserDataCommand.Run(false, path, _ => throw new InvalidOperationException()));
            File.WriteAllText(path, """{"ExclusionRules":[null]}""");
            Assert.Equal(1, UserDataCommand.Run(true, path, _ => throw new InvalidOperationException()));
            File.WriteAllText(path, """{"DataDirectoryOverride":"fixture"}""");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(1, UserDataCommand.Run(true, path, _ => throw new InvalidOperationException()));
            Assert.Equal(0, UserDataCommand.Run(true, path, s => s.DataDirectoryOverride == "fixture"));
            Assert.Equal(1, UserDataCommand.Run(true, path, _ => false));
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Selecting_a_data_folder_only_redirects_history_and_images()
    {
        // Pure path calculation: do not open anything under the default root.
        var initial = AppPaths.DataDirectory;
        var config = AppPaths.SettingsFile;
        var library = Path.Combine(Path.GetTempPath(), "shiyu-path-" + Guid.NewGuid().ToString("N"));
        try
        {
            AppPaths.UseDirectory(" " + library + " ");
            Assert.Equal(Path.Combine(library, "history.db"), AppPaths.DatabaseFile);
            Assert.Equal(Path.Combine(library, "images"), AppPaths.ImageDirectory);
            Assert.Equal(config, AppPaths.SettingsFile);
            AppPaths.UseDirectory("");
            Assert.Equal(AppPaths.DefaultRoot, AppPaths.DataDirectory);
            Assert.False(Directory.Exists(library));
        }
        finally { AppPaths.UseDirectory(initial); }
    }
}
