#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

public partial class SettingsWindow
{
    internal static async void ProbeLocation(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || DebugOverrides.ProbeDirectory is not { } root
            || !DataLocation.Same(root, AppPaths.DataDirectory)
            || !DataLocation.Same(root, Path.GetDirectoryName(AppPaths.SettingsFile)!)) return;
        var log = new StringBuilder();
        var stage = "start";
        var settings = new SettingsStore(new AppSettings());
        var before = shell.Store.Count();
        void Check(string key, bool ok) => log.AppendLine($"{key}={ok}");
        static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        static void Click(Button button)
        {
            if (!button.IsVisible || !button.IsEnabled || button.ActualWidth <= 0) throw new InvalidOperationException();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        static async Task WaitFor(Button button)
        {
            for (int i = 0; i < 200 && !button.IsEnabled; i++) await Task.Delay(20);
            if (!button.IsEnabled) throw new TimeoutException();
            await Settle();
        }
        SettingsWindow? window = null;
        try
        {
            settings.Current.Save(AppPaths.SettingsFile);
            var original = File.ReadAllBytes(AppPaths.SettingsFile);
            var target = Directory.CreateDirectory(Path.Combine(root, "library-" + Guid.NewGuid().ToString("N"))).FullName;
            var invalid = Directory.CreateDirectory(Path.Combine(root, "other-data")).FullName;
            File.WriteAllText(Path.Combine(invalid, "keep.txt"), "fixture");
            window = new SettingsWindow(settings) { Width = 640, Height = 510, ShowActivated = false };
            window.Show();
            window.JumpToItem("store.usage");
            await Settle();
            var usage = window._rows["store.usage"];
            var refresh = Descendants(usage).OfType<Button>().Single(b => Equals(b.Content, "刷新"));
            await WaitFor(refresh);
            Click(refresh);
            await WaitFor(refresh);
            var repeated = refresh.IsVisible && Descendants(usage).OfType<Button>().Any(b => Equals(b.Content, "打开数据文件夹") && b.IsVisible);
            if (repeated)
            {
                Click(refresh);
                await WaitFor(refresh);
            }
            Check("refresh", repeated && refresh.IsVisible && Descendants(usage).OfType<TextBlock>().Any(t => t.Text.StartsWith("合计")));
            stage = "directory";
            window.JumpToItem("store.directory");
            await Settle();
            var row = window._rows["store.directory"];
            var input = window._directoryBox!;
            var apply = Descendants(row).OfType<Button>().Single(b => Equals(b.Content, "应用"));
            bool Says(string part) => Descendants(row).OfType<TextBlock>().Any(t => t.IsVisible && t.Text.Contains(part));
            Check("current", Says("当前使用") && Says(root) && !Says("重启后使用"));
            input.Text = "relative";
            Click(apply);
            await WaitFor(apply);
            Check("invalid", Says("完整路径") && settings.Current.DataDirectoryOverride.Length == 0);
            input.Text = Path.Combine(root, "OneDrive", "test");
            await Settle();
            Check("cloud", Says("同步") && Says("未应用"));
            input.Text = target;
            await Settle();
            Check("draft", Says("未应用") && original.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)));
            Check("fit", input.ActualWidth > 80 && apply.ActualWidth > 20 &&
                apply.TranslatePoint(new Point(apply.ActualWidth, 0), row).X <= row.ActualWidth);

            async Task Confirm(bool yes, Action? during = null)
            {
                var response = window.Dispatcher.InvokeAsync(() =>
                {
                    if (window.OwnedWindows.OfType<Window>().SingleOrDefault(w => w.Title == "更改数据位置") is not { } dialog)
                        return false;
                    try
                    {
                        var message = Descendants(dialog).OfType<TextBlock>().Any(t => t.Text.Contains("不会搬移"));
                        during?.Invoke();
                        Click(Descendants(dialog).OfType<Button>().Single(b => Equals(b.Content, yes ? "重启后切换" : "取消")));
                        return message;
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(apply);
                if (!await response) throw new InvalidOperationException();
                await WaitFor(apply);
            }
            stage = "confirm";
            await Confirm(false);
            Check("cancel", original.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)) && !Directory.EnumerateFileSystemEntries(target).Any());
            await Confirm(true, () => input.Text = invalid);
            Check("stale", original.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)) && input.Text == invalid
                && settings.Current.DataDirectoryOverride.Length == 0);
            await Confirm(true);
            Check("nonempty", Says("空文件夹") && File.ReadAllText(Path.Combine(invalid, "keep.txt")) == "fixture"
                && original.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)));
            input.Text = target;
            using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Confirm(true);
            Check("writeFailure", Says("没有生效") && settings.Current.DataDirectoryOverride.Length == 0 && Says("未应用"));
            await Confirm(true);
            Check("pending", Says("重启后使用") && Says(target) && Says(root) && !Says("未应用") && !Says("没有生效")
                && AppSettings.Load(AppPaths.SettingsFile).DataDirectoryOverride == target);
            var planned = AppSettings.Load(AppPaths.SettingsFile);
            Check("identity", planned.ActiveLibrary is { DatabaseId: not null } active && planned.PendingLibrary is { DatabaseId: null } pending
                && active.DatabaseId == LibraryFileId.Read(AppPaths.DatabaseFile)
                && pending.FolderId == LibraryFileId.Read(target));
            Check("source", DataLocation.Same(root, AppPaths.DataDirectory) && shell.Store.Count() == before
                && !Directory.EnumerateFileSystemEntries(target).Any());
            stage = "revert";
            input.Text = "";
            Click(apply);
            await WaitFor(apply);
            Check("revert", settings.Current.DataDirectoryOverride.Length == 0 && !Says("重启后使用")
                && !Says("未应用") && Says("当前使用") && shell.Store.Count() == before);
            input.Text = target;
            await Confirm(true);
            Click(window._undoDirectory);
            await WaitFor(apply);
            Check("undo", !window._undoDirectory.IsVisible && settings.Current.DataDirectoryOverride == ""
                && AppSettings.Load(AppPaths.SettingsFile) is { DataDirectoryOverride: "", PendingLibrary: null } && !Says("重启后使用"));
            stage = "recovery";
            input.Text = target;
            await Confirm(true);
            window.Close();
            await LibraryRecoveryWindow.ProbeRecovery(shell, root, target, before, Check);
        }
        catch (Exception failure)
        {
            // expected: avoid leaking a folder name or any part of the settings file.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            if (window?.IsVisible == true) window.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(root, "location.log"), log.ToString());
        }
    }
}

internal sealed partial class LibraryRecoveryWindow
{
    internal static async Task ProbeRecovery(AppShell shell, string root, string target, int count, Action<string, bool> check)
    {
        var file = AppPaths.SettingsFile;
        var before = File.ReadAllBytes(file);
        var offline = target + ".offline";
        var db = Path.Combine(target, "history.db");
        LibraryStartup Restart()
        {
            var loaded = SettingsStore.ReadForStartup(file, requireExisting: true);
            if (loaded.Store is null || !DataLocation.Same(loaded.Store.Current.DataDirectoryOverride, target)
                || !DataLocation.Same(loaded.Store.Current.ActiveLibrary!.Directory, root))
                throw new InvalidOperationException();
            return new LibraryStartup(loaded.Store, file, LibraryFileId.Read);
        }
        async Task<LibraryRecoveryWindow> Blocked(LibraryStartup startup)
        {
            var failed = OpenInitial(startup.Open, Application.Current.Dispatcher.VerifyAccess);
            if (failed.Store is not null)
            {
                failed.Store.Dispose();
                throw new InvalidOperationException();
            }
            var window = new LibraryRecoveryWindow(startup, failed) { ShowActivated = false, Width = 380 };
            window.Show();
            await SurfaceLayoutProbes.Settle();
            return window;
        }
        static async Task Click(LibraryRecoveryWindow window, Button button)
        {
            if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 300 && window._busy; i++) await Task.Delay(20);
            if (window._busy) throw new TimeoutException();
            await SurfaceLayoutProbes.Settle();
        }

        Directory.Move(target, offline);
        var cancel = await Blocked(Restart());
        check("blocked", cancel._error.Message.Contains("不可用") && !Directory.Exists(target) && cancel._opened is null
            && cancel._exit.IsCancel && ReferenceEquals(FocusManager.GetFocusedElement(cancel), cancel._exit));
        check("actions", SurfaceLayoutProbes.Inside(cancel._actions, cancel._exit, cancel._retry, cancel._choose, cancel._previous));
        await Click(cancel, cancel._exit);
        check("exit", !cancel.IsVisible && cancel._opened is null && before.SequenceEqual(File.ReadAllBytes(file)));

        Directory.CreateDirectory(target);
        var previous = await Blocked(Restart());
        check("replaced", previous._error.Message.Contains("不一致") && !Directory.EnumerateFileSystemEntries(target).Any());
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Click(previous, previous._previous);
        check("previousLocked", previous.IsVisible && previous._error.Message.Contains("设置")
            && previous._opened is null && before.SequenceEqual(File.ReadAllBytes(file)));
        await Click(previous, previous._previous);
        using (var returned = previous._opened?.Store)
            check("previous", !previous.IsVisible && returned?.Count() == count && !File.Exists(db)
                && AppSettings.Load(file) is { DataDirectoryOverride: "", PendingLibrary: null });
        var local = File.ReadAllBytes(file);

        // Replay the confirmed setting in this isolated fixture, then put
        // back the same directory, exactly as reconnecting the disk would.
        File.WriteAllBytes(file, before);
        Directory.Delete(target);
        var retry = await Blocked(Restart());
        await Click(retry, retry._retry);
        check("stillOffline", retry.IsVisible && retry._opened is null && !Directory.Exists(target)
            && before.SequenceEqual(File.ReadAllBytes(file)));
        Directory.Move(offline, target);
        await Click(retry, retry._retry);
        using (var created = retry._opened?.Store)
        {
            check("reconnected", !retry.IsVisible && created?.Count() == 0
                && AppSettings.Load(file) is { PendingLibrary: null, ActiveLibrary.DatabaseId: not null });
            created!.Append("only-in-new-library", null, DateTimeOffset.UtcNow);
        }
        var active = SettingsStore.ReadForStartup(file, requireExisting: true).Store ?? throw new InvalidOperationException();
        var opening = new LibraryStartup(active, file, LibraryFileId.Read);
        using var started = new ManualResetEventSlim();
        using var prepared = new ManualResetEventSlim();
        var onUi = Application.Current.Dispatcher;
        var overlaps = false;
        var offDispatcher = false;
        var opens = 0;
        var first = OpenInitial(() =>
        {
            opens++;
            offDispatcher = !onUi.CheckAccess();
            started.Set();
            if (!prepared.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
            return opening.Open();
        }, () =>
        {
            onUi.VerifyAccess();
            overlaps = started.Wait(TimeSpan.FromSeconds(3));
            prepared.Set();
        });
        check("parallel", overlaps && offDispatcher && opens == 1 && onUi.CheckAccess());
        if (first.Store is null) throw new InvalidOperationException();
        using (var reopened = Resolve(opening, first)?.Store)
            check("reopened", reopened?.MostRecent()?.Text == "only-in-new-library" && reopened.Count() == 1);
        // A failed WPF resource load must join the worker and release its
        // SQLite handle before the caller can attempt another startup.
        var opened = false;
        var failedTheme = false;
        try
        {
            OpenInitial(() =>
            {
                var result = opening.Open();
                opened = result.Store is not null;
                return result;
            }, () => throw new InvalidOperationException("fixture-theme"));
        }
        catch (InvalidOperationException e) when (e.Message == "fixture-theme")
        {
            // expected: the caller sees the original failure.
            failedTheme = true;
        }
        using (var exclusive = File.Open(db, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check("themeFailure", opened && failedTheme && exclusive.Length > 0);
        var failedOpen = false;
        try
        {
            OpenInitial(() => throw new IOException("fixture-open"), onUi.VerifyAccess);
        }
        catch (IOException e) when (e.Message == "fixture-open")
        {
            // expected: do not wrap a worker exception as an empty library.
            failedOpen = true;
        }
        check("openFailure", failedOpen);
        check("isolated", shell.Store.Count() == count && DataLocation.Same(root, AppPaths.DataDirectory)
            && shell.Store.MostRecent()?.Text != "only-in-new-library");
        File.WriteAllBytes(file, local);
        File.Delete(db);
        Directory.Delete(target);
    }
}
#endif
