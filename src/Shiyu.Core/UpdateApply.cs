namespace Shiyu.Core;

/// <summary>How the staged swap ended.</summary>
public enum ApplyOutcome
{
    /// <summary>The new version is in place and the old one is gone.</summary>
    Applied,

    /// <summary>Something refused mid-swap; the original was restored and still boots.</summary>
    RolledBack,

    /// <summary>Nothing to apply.</summary>
    NothingStaged,

    /// <summary>A recovery copy must be preserved. Do not claim rollback succeeded.</summary>
    RecoveryRequired,
}

/// <summary>
/// The final act of updating (ticket 28): the staged copy of the new version
/// replaces the installed one, in a way that cannot strand the user without a
/// bootable application.
///
/// It runs inside the NEW executable, launched from the staging directory
/// while the old one is still running — a process cannot replace its own
/// files. Wait the old process out, back up the files being replaced, then
/// commit one file at a time. Undo only committed changes on failure. The
/// data directory is never touched: history, images and settings survive by
/// construction, and any database schema change rides the existing
/// add-only migration path when the new version first opens the store.
/// </summary>
public static class UpdateApply
{
    /// <param name="stagedDirectory">The extracted new version.</param>
    /// <param name="installDirectory">Where the running application lives.</param>
    /// <param name="backupDirectory">Scratch space for the rollback copy; cleaned on success.</param>
    /// <param name="oldProcessId">The process being replaced, if it is still running.</param>
    /// <param name="waitForOldProcess">Injection point: blocks until the old process is gone or timed out.</param>
    public static ApplyOutcome Finalize(
        string stagedDirectory,
        string installDirectory,
        string backupDirectory,
        int? oldProcessId,
        Func<int, bool> waitForOldProcess)
    {
        var committed = new Stack<(string Target, string? Backup)>();
        var created = new Stack<string>();
        var ownBackup = false;
        try
        {
            if (!File.Exists(Path.Combine(stagedDirectory, "Shiyu.App.exe"))) return ApplyOutcome.NothingStaged;
            if (oldProcessId is { } pid && !waitForOldProcess(pid)) return ApplyOutcome.RolledBack;
            if (HasRecoveryCopy(backupDirectory)) return ApplyOutcome.RecoveryRequired;
            if (!Directory.Exists(installDirectory)) return ApplyOutcome.RolledBack;

            var files = Directory.GetFiles(stagedDirectory, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(backupDirectory);
            ownBackup = true;
            var plan = new List<(string Source, string Target, string? Backup)>(files.Length);
            foreach (var source in files)
            {
                var relative = Path.GetRelativePath(stagedDirectory, source);
                var target = Path.Combine(installDirectory, relative);
                string? backup = null;
                if (File.Exists(target))
                {
                    backup = Path.Combine(backupDirectory, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup);
                }
                plan.Add((source, target, backup));
            }

            foreach (var (source, target, backup) in plan)
            {
                EnsureParent(Path.GetDirectoryName(target)!, created);
                Publish(source, target, overwrite: backup is not null);
                committed.Push((target, backup));
            }
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.UpdateApplyFailed, failure, ("stage", 2));
            // A locked file that was never replaced must not block restoration
            // of the rest. Nor is a partial backup ever copied over the install.
            var restored = true;
            foreach (var (target, backup) in committed)
            {
                restored &= Attempt(() =>
                {
                    if (backup is null) File.Delete(target);
                    else Publish(backup, target, overwrite: true);
                });
            }
            foreach (var directory in created)
                restored &= Attempt(() => Directory.Delete(directory, recursive: false));
            if (!restored) return ApplyOutcome.RecoveryRequired;
            if (ownBackup) Attempt(() => Directory.Delete(backupDirectory, recursive: true));
            return ApplyOutcome.RolledBack;
        }

        Attempt(() => Directory.Delete(backupDirectory, recursive: true));
        return ApplyOutcome.Applied;
    }

    internal static bool HasRecoveryCopy(string backupDirectory) =>
        Directory.Exists(backupDirectory) && Directory.EnumerateFileSystemEntries(backupDirectory).Any();

    private static void EnsureParent(string directory, Stack<string> created)
    {
        if (Directory.Exists(directory)) return;
        if (Path.GetDirectoryName(directory) is { } parent) EnsureParent(parent, created);
        Directory.CreateDirectory(directory);
        created.Push(directory);
    }

    // Never truncate an installed file during a copy (e.g. if the disk fills).
    // The final rename stays on the target's volume, even with a moved library.
    private static void Publish(string source, string target, bool overwrite)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".shiyu-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, target, overwrite);
        }
        catch
        {
            Attempt(() => File.Delete(temporary));
            throw;
        }
    }

    private static bool Attempt(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Log.Event(LogEvent.UpdateApplyFailed, failure, ("stage", 3));
            return false;
        }
    }
}
