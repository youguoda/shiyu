using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

/// <summary>A null database id means that creation was approved in this
/// specific empty directory. A missing id is not this explicit approval.</summary>
public sealed record LibraryBinding(string Directory, string FolderId, [property: JsonRequired] string? DatabaseId);

public sealed record LibrarySwitch(LibraryBinding Source, LibraryBinding Target)
{
    public AppSettings ApplyTo(AppSettings settings, string defaultDirectory) => settings with
    {
        DataDirectoryOverride = DataLocation.Same(Target.Directory, defaultDirectory) ? "" : Target.Directory,
        ActiveLibrary = Source,
        PendingLibrary = Target,
    };
}

public sealed record LibraryOpenResult(EntryStore? Store, string Directory, string? Error);

/// <summary>Resolve the library before attaching any background service. No
/// fallback is implicit: a previous or manually selected library must exist.</summary>
public sealed class LibraryStartup(SettingsStore settings, string settingsFile, Func<string, string> identify)
{
    private readonly string _default = Path.GetDirectoryName(settingsFile)!;
    private LibraryBinding? _awaitingCommit;
    private const string Changed = "数据位置与确认时不一致。请接回原来的磁盘，或重新选择已有历史库。";
    private const string Missing = "找不到原来的 history.db。请检查磁盘和数据文件夹，拾语不会在这里自动建立空库。";
    private const string Overlap = "历史库不能与更新暂存目录重叠。请选择其他文件夹，避免更新时误清理数据。";

    // Either library might be the one cleaning up its updates folder later.
    private static bool OverlapsUpdates(string left, string right)
    {
        static bool Inside(string folder, string root)
        {
            var relative = Path.GetRelativePath(UpdateStaging.Root(root), folder);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        return Inside(left, right) || Inside(right, left);
    }

    public string? PreviousDirectory => settings.Current is { PendingLibrary: not null, ActiveLibrary: { } source }
        ? source.Directory : null;

    public static (LibrarySwitch? Change, string? Error) PrepareSwitch(
        string source, string target, string defaultDirectory, Func<string, string> identify)
    {
        try
        {
            if (DataLocation.Resolve(target, "") is not { } folder || !Directory.Exists(folder))
                return (null, "请先创建并选择一个可用的文件夹。");
            if (OverlapsUpdates(folder, source) || OverlapsUpdates(folder, defaultDirectory)) return (null, Overlap);
            var active = Capture(source, identify);
            if (active.DatabaseId is null) return (null, Missing);
            var candidate = Capture(folder, identify);
            var error = DataLocation.CheckTarget(folder, DataLocation.Same(folder, defaultDirectory));
            if (error is not null) return (null, error);
            if (candidate != Capture(folder, identify)) return (null, Changed);
            return (new LibrarySwitch(active, candidate), null);
        }
        catch (Exception failure) when (IsStorageFailure(failure))
        {
            // expected: media can disappear while the settings dialog is open.
            return (null, Describe(failure));
        }
    }

    public LibraryOpenResult Open() => Open(path => EntryStore.CreateLibrary(path));

    internal LibraryOpenResult Open(Func<string, EntryStore> create)
    {
        var current = settings.Current;
        var expected = current.PendingLibrary ?? current.ActiveLibrary;
        var location = DataLocation.Resolve(current.DataDirectoryOverride, _default);
        if (location is null || (expected is not null && !DataLocation.Same(location, expected.Directory)))
            return new(null, location ?? "", Changed);

        // A newly built database may have reached disk before the settings
        // replacement was refused. Trust only this process's exact file on retry.
        if (_awaitingCommit is { } created && DataLocation.Same(location, created.Directory))
            return TryOpen(location, created, null, commit: true);

        var initial = expected is null && DataLocation.Same(location, _default);
        var mayCreate = initial || current.PendingLibrary is { DatabaseId: null };
        return TryOpen(location, expected, mayCreate ? create : null,
            commit: expected is null || current.PendingLibrary is not null);
    }

    public LibraryOpenResult ReturnToPrevious() =>
        PreviousDirectory is { } directory && settings.Current.ActiveLibrary is { DatabaseId: not null } previous
            ? TryOpen(directory, previous, null, commit: true) : new(null, "", Missing);

    public LibraryOpenResult ChooseExisting(string directory) =>
        DataLocation.Resolve(directory, "") is { } location
            ? TryOpen(location, null, null, commit: true) : new(null, "", Missing);

    private LibraryOpenResult TryOpen(string directory, LibraryBinding? expected, Func<string, EntryStore>? create, bool commit)
    {
        LibraryOpenResult Block(string error) => new(null, directory, error);
        EntryStore? store = null;
        try
        {
            if (DataLocation.Resolve(directory, "") is null) return Block(Changed);
            if (OverlapsUpdates(directory, _default) ||
                (settings.Current.ActiveLibrary is { } active && DataLocation.Resolve(active.Directory, "") is { } source
                    && OverlapsUpdates(directory, source))) return Block(Overlap);
            var isDefault = DataLocation.Same(directory, _default);
            if (!Directory.Exists(directory))
            {
                if (expected is not null || !isDefault || create is null)
                    return Block("数据文件夹不可用。请检查磁盘连接或文件夹权限，恢复后重试。");
                Directory.CreateDirectory(directory);
            }

            var found = Capture(directory, identify);
            if (found.DatabaseId is null && create is null) return Block(Missing);
            if (expected is not null && (expected.FolderId != found.FolderId || expected.DatabaseId != found.DatabaseId))
                return Block(Changed);

            if (DataLocation.CheckTarget(directory, isDefault) is { } error) return Block(error);
            if (found != Capture(directory, identify)) return Block(Changed);
            var path = Path.Combine(directory, "history.db");
            store = found.DatabaseId is null ? create!(path) : EntryStore.OpenExisting(path);

            var opened = Capture(directory, identify);
            if (opened.FolderId != found.FolderId || opened.DatabaseId is null
                || (found.DatabaseId is not null && opened.DatabaseId != found.DatabaseId))
                return Block(Changed);

            if (found.DatabaseId is null) _awaitingCommit = opened;
            if (commit)
            {
                try
                {
                    settings.Update(s => s with
                    {
                        DataDirectoryOverride = isDefault ? "" : directory,
                        ActiveLibrary = opened,
                        PendingLibrary = null,
                    }, settingsFile);
                }
                catch (InvalidOperationException)
                {
                    // expected: the settings serializer can refuse to persist a protected field.
                    return Block("无法安全保存设置。请检查本机账户和设置文件后重试。");
                }
                _awaitingCommit = null;
            }

            var result = new LibraryOpenResult(store, directory, null);
            store = null; // ownership moves to the application only after the settings commit
            return result;
        }
        catch (Exception failure) when (IsStorageFailure(failure))
        {
            // expected: no log sink is attached until the user has a usable library.
            return Block(Describe(failure));
        }
        finally
        {
            store?.Dispose();
        }
    }

    private static LibraryBinding Capture(string folder, Func<string, string> identify)
    {
        var path = Path.Combine(folder, "history.db");
        return new(folder, identify(folder), File.Exists(path) ? identify(path) : null);
    }

    private static bool IsStorageFailure(Exception failure) =>
        failure is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or SettingsSaveException;

    private static string Describe(Exception failure) => failure switch
    {
        _ when DataLocation.IsFull(failure) => DataLocation.FullMessage,
        SettingsSaveException => "设置未能保存，尚未开始记录。请检查设置文件是否被占用或磁盘已满，再重试或重新选择已有历史库。",
        SqliteException { SqliteErrorCode: 5 or 6 } => "历史库正被占用。请关闭其他使用它的程序后重试。",
        SqliteException or InvalidDataException => "无法打开历史库。请检查数据库是否损坏、版本过新或被占用。",
        _ => "无法读写数据位置。请检查磁盘、文件夹权限和剩余空间后重试。",
    };
}
