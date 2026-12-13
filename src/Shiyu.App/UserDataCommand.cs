using System.IO;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 卸载程序的「同时删除数据」（ADR-0015）：<c>Shiyu.App.exe --remove-user-data</c> 删掉拾语的数据
/// 就退出，不建窗口、不进托盘。删什么由 Core 的 <see cref="UserDataRemoval"/> 定：默认位置整个删，
/// 挪去的「数据位置」只删拾语认得的。拾语还开着就一样不删——库文件正被占用，删一半比不删更糟。
/// </summary>
internal static class UserDataCommand
{
    public const string Switch = "--remove-user-data";
    internal static bool Requested(string[] arguments) => arguments is [Switch];

    /// <summary>
    /// 参数正是这个开关时执行，返回退出码：0 删干净了，1 有删不掉的，2 拾语还开着、没动。
    /// 不是这个开关返回 null，照常启动。
    /// </summary>
    public static int? TryRun(string[] arguments)
    {
        if (!Requested(arguments))
        {
            return null;
        }

        using var instance = SingleInstance.Acquire("Shiyu");
        return Run(instance.IsOnlyInstance, AppPaths.SettingsFile, Remove);
    }

    internal static int Run(bool exclusive, string settingsPath, Func<AppSettings, bool> remove)
    {
        if (!exclusive) return 2;

        // Do not treat an unreadable settings file as a fresh install, or a
        // pending switch as proof that its target belongs to this installation.
        if (SettingsStore.ReadForStartup(settingsPath).Store?.Current is not { } settings) return 1;
        return remove(settings) ? 0 : 1;
    }

    private static bool Remove(AppSettings settings)
    {
        var failed = UserDataRemoval.RemoveConfigured(AppPaths.DefaultRoot, settings, LibraryFileId.Read);

        // The update helper's trace sits in %TEMP%; it is ours too.
        try
        {
            File.Delete(Path.Combine(Path.GetTempPath(), "shiyu-apply.log"));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // expected: 一份更新留下的跟踪记录删不掉，不算数据没删干净。
        }

        return failed.Count == 0;
    }
}
