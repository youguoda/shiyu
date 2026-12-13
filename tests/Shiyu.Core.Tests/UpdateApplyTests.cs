using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class UpdateApplyTests
{
    private static void Write(string root, string relative, string content)
    {
        var path = System.IO.Path.Combine(root, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Read(string root, string relative)
        => File.ReadAllText(System.IO.Path.Combine(root, relative));

    [Fact]
    public void The_swap_replaces_the_install_and_cleans_up()
    {
        using var area = new TempDirectory();
        var staged = System.IO.Path.Combine(area.Path, "staged");
        var install = System.IO.Path.Combine(area.Path, "install");
        var backup = System.IO.Path.Combine(area.Path, "backup");
        Directory.CreateDirectory(install);
        Write(install, "Shiyu.App.exe", "old");
        Write(install, "Shiyu.Core.dll", "old core");

        Write(staged, "Shiyu.App.exe", "NEW");
        Write(staged, "Shiyu.Core.dll", "NEW core");
        Write(staged, "Shiyu.Windows.dll", "new file");

        var outcome = UpdateApply.Finalize(staged, install, backup, oldProcessId: null, waitForOldProcess: _ => true);

        Assert.Equal(ApplyOutcome.Applied, outcome);
        Assert.Equal("NEW", Read(install, "Shiyu.App.exe"));
        Assert.Equal("NEW core", Read(install, "Shiyu.Core.dll"));
        Assert.Equal("new file", Read(install, "Shiyu.Windows.dll"));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void An_empty_stage_is_nothing_to_apply()
    {
        using var area = new TempDirectory();
        var install = System.IO.Path.Combine(area.Path, "install");
        Directory.CreateDirectory(install);

        var outcome = UpdateApply.Finalize(
            System.IO.Path.Combine(area.Path, "staged"), install,
            System.IO.Path.Combine(area.Path, "backup"), null, _ => true);

        Assert.Equal(ApplyOutcome.NothingStaged, outcome);
    }

    [Fact]
    public void A_refusing_target_rolls_the_install_back_to_bootable()
    {
        using var area = new TempDirectory();
        var staged = System.IO.Path.Combine(area.Path, "staged");
        var install = System.IO.Path.Combine(area.Path, "install");
        var backup = System.IO.Path.Combine(area.Path, "backup");
        Directory.CreateDirectory(install);
        Write(install, "Shiyu.App.exe", "old bootable");

        Write(staged, "Shiyu.App.exe", "new");

        // The refusal: a target file that cannot be overwritten — read-only
        // does it on Windows.
        var locked = System.IO.Path.Combine(install, "Shiyu.App.exe");
        var attributes = File.GetAttributes(locked);

        try
        {
            File.SetAttributes(locked, attributes | FileAttributes.ReadOnly);

            var outcome = UpdateApply.Finalize(staged, install, backup, null, _ => true);

            Assert.Equal(ApplyOutcome.RolledBack, outcome);
            Assert.Equal("old bootable", File.ReadAllText(locked));
        }
        finally
        {
            File.SetAttributes(locked, attributes);
        }
    }

    [Fact]
    public void An_old_process_that_never_exits_aborts_without_touching_anything()
    {
        using var area = new TempDirectory();
        var staged = System.IO.Path.Combine(area.Path, "staged");
        var install = System.IO.Path.Combine(area.Path, "install");
        Directory.CreateDirectory(install);
        Write(install, "Shiyu.App.exe", "old");
        Write(staged, "Shiyu.App.exe", "new");

        var outcome = UpdateApply.Finalize(
            staged, install, System.IO.Path.Combine(area.Path, "backup"),
            oldProcessId: 42, waitForOldProcess: _ => false);

        Assert.Equal(ApplyOutcome.RolledBack, outcome);
        Assert.Equal("old", Read(install, "Shiyu.App.exe"));
    }

    [Fact]
    public void A_late_locked_file_rolls_back_changes_and_removes_only_new_files_and_directories()
    {
        using var area = new TempDirectory();
        var staged = Path.Combine(area.Path, "staged");
        var install = Path.Combine(area.Path, "install");
        var backup = Path.Combine(area.Path, "backup");
        Write(install, "Shiyu.App.exe", "old");
        Write(install, "other/user.txt", "keep");
        Directory.CreateDirectory(Path.Combine(install, "empty"));
        Write(install, "zz/runtime.dll", "locked");
        Write(staged, "Shiyu.App.exe", "new");
        Write(staged, "added.dll", "new");
        Write(staged, "empty/created.txt", "new");
        Write(staged, "new/sub/file.txt", "new");
        Write(staged, "zz/runtime.dll", "replace");
        var locked = Path.Combine(install, "zz/runtime.dll");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(ApplyOutcome.RolledBack, UpdateApply.Finalize(staged, install, backup, null, _ => true));
            Assert.Equal("old", Read(install, "Shiyu.App.exe"));
            Assert.Equal("keep", Read(install, "other/user.txt"));
            Assert.Equal("locked", Read(install, "zz/runtime.dll"));
            Assert.Equal(3, Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories).Count());
            Assert.True(Directory.Exists(Path.Combine(install, "empty")));
            Assert.False(Directory.Exists(Path.Combine(install, "new")));
        }
        Assert.Equal(ApplyOutcome.Applied, UpdateApply.Finalize(staged, install, backup, null, _ => true));
        Assert.Equal("new", Read(install, "Shiyu.App.exe"));
        Assert.Equal("new", Read(install, "new/sub/file.txt"));
        Assert.Equal("replace", Read(install, "zz/runtime.dll"));
        Assert.Equal("keep", Read(install, "other/user.txt"));
    }

    [Fact]
    public void A_backup_path_held_by_a_file_cannot_escape_or_modify_the_install()
    {
        using var area = new TempDirectory();
        var staged = Path.Combine(area.Path, "staged");
        var install = Path.Combine(area.Path, "install");
        var backup = Path.Combine(area.Path, "backup");
        Write(staged, "Shiyu.App.exe", "new");
        Write(install, "Shiyu.App.exe", "old");
        File.WriteAllText(backup, "unrelated");
        Assert.Equal(ApplyOutcome.RolledBack, UpdateApply.Finalize(staged, install, backup, null, _ => true));
        Assert.Equal("old", Read(install, "Shiyu.App.exe"));
        Assert.Equal("unrelated", File.ReadAllText(backup));
    }

    [Fact]
    public void A_mixed_stage_without_the_application_never_overwrites_dependencies()
    {
        using var area = new TempDirectory();
        var staged = Path.Combine(area.Path, "staged");
        var install = Path.Combine(area.Path, "install");
        Write(staged, "Shiyu.Core.dll", "new");
        Write(install, "Shiyu.Core.dll", "old");
        var outcome = UpdateApply.Finalize(staged, install, Path.Combine(area.Path, "backup"), null, _ => true);
        Assert.Equal(ApplyOutcome.NothingStaged, outcome);
        Assert.Equal("old", Read(install, "Shiyu.Core.dll"));
    }

    [Fact]
    public void A_previous_recovery_copy_is_never_replaced_by_a_new_attempt()
    {
        using var area = new TempDirectory();
        var staged = UpdateStaging.StagedDirectory(area.Path);
        var install = Path.Combine(area.Path, "install");
        var backup = Path.Combine(UpdateStaging.Root(area.Path), "backup");
        Write(backup, "Shiyu.App.exe", "known good");
        Write(staged, "Shiyu.App.exe", "new");
        Write(install, "Shiyu.App.exe", "unknown");
        var outcome = UpdateApply.Finalize(staged, install, backup, null, _ => true);
        Assert.NotEqual(ApplyOutcome.Applied, outcome);
        UpdateStaging.TryReset(area.Path);
        Assert.Equal("known good", Read(backup, "Shiyu.App.exe"));
        Assert.Equal("unknown", Read(install, "Shiyu.App.exe"));
    }

    [Fact]
    public void The_old_process_wait_failing_never_touches_the_installed_files()
    {
        using var area = new TempDirectory();
        var staged = Path.Combine(area.Path, "staged");
        var install = Path.Combine(area.Path, "install");
        Write(staged, "Shiyu.App.exe", "new");
        Write(install, "Shiyu.App.exe", "old");
        var outcome = UpdateApply.Finalize(staged, install, Path.Combine(area.Path, "backup"), 12,
            _ => throw new System.ComponentModel.Win32Exception("cannot wait"));
        Assert.Equal(ApplyOutcome.RolledBack, outcome);
        Assert.Equal("old", Read(install, "Shiyu.App.exe"));
    }

    [Fact]
    public void A_second_refusal_during_recovery_keeps_the_backup_and_does_not_stop_other_restores()
    {
        using var area = new TempDirectory();
        var staged = UpdateStaging.StagedDirectory(area.Path);
        var install = Path.Combine(area.Path, "install");
        var backup = Path.Combine(UpdateStaging.Root(area.Path), "backup");
        Write(install, "Shiyu.App.exe", "old");
        Write(install, "x.txt", "original");
        Write(install, "z.txt", "locked");
        Write(staged, "Shiyu.App.exe", "new");
        Write(staged, "x.txt", "unwritable");
        Write(staged, "z.txt", "new");
        // Windows copies the read-only attribute. This change commits before
        // the final lock, but rolling that one file back will then be refused.
        File.SetAttributes(Path.Combine(staged, "x.txt"), FileAttributes.ReadOnly);
        using var held = File.Open(Path.Combine(install, "z.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = UpdateApply.Finalize(staged, install, backup, null, _ => true);
        Assert.Equal(ApplyOutcome.RecoveryRequired, result);
        Assert.Equal("old", Read(install, "Shiyu.App.exe"));
        Assert.Equal("locked", Read(install, "z.txt"));
        UpdateStaging.TryReset(area.Path);
        Assert.Equal("original", Read(backup, "x.txt"));
    }
}
