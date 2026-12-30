using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// 定期备份的目录枚举不再占界面线程（10WH 第三轮 C5）：AutoBackupModule.DescribeAsync 在后台
/// 线程上枚举，AutoBackupRow 的 Loaded/Refresh 立即返回、结果稍后回填，旧结果/下屏后不覆盖。
/// 用 AutoBackupModule.ListFolder 测试接缝模拟慢目录，不碰真实 UNC/同步盘。
/// </summary>
[Collection(nameof(StaHost))]
public sealed class AutoBackupOffThreadTests(StaHost ui)
{
    private static readonly Func<string, IEnumerable<string>> DefaultListFolder = AutoBackupModule.ListFolder;

    private static string BackupName(DateTime at) => AutoBackupSchedule.FileName(at);

    // ListFolder 是进程级静态接缝：每个用例用完必须还原，避免按执行顺序互相污染。
    private static async Task WithListFolderAsync(Func<string, IEnumerable<string>> hook, Func<Task> test)
    {
        AutoBackupModule.ListFolder = hook;
        try
        {
            await test();
        }
        finally
        {
            AutoBackupModule.ListFolder = DefaultListFolder;
        }
    }

    private static void WithListFolder(Func<string, IEnumerable<string>> hook, Action test)
    {
        AutoBackupModule.ListFolder = hook;
        try
        {
            test();
        }
        finally
        {
            AutoBackupModule.ListFolder = DefaultListFolder;
        }
    }

    [Fact]
    public async Task DescribeAsync_returns_folder_state_or_could_not_read_without_throwing()
    {
        Assert.Equal("还没选文件夹。", await AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = "  " }));

        var missing = Path.Combine(Path.GetTempPath(), "shiyu-missing-" + Guid.NewGuid().ToString("N"));
        Assert.Equal("现在读不了这个文件夹（移动硬盘没插？没有权限？）。",
            await AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = missing }));

        var root = Directory.CreateTempSubdirectory("shiyu-autobackup-describe-");
        try
        {
            await WithListFolderAsync(_ => throw new UnauthorizedAccessException("fixture"), async () =>
            {
                Assert.Equal("现在读不了这个文件夹（移动硬盘没插？没有权限？）。",
                    await AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = @"X:\fixture" }));
            });

            await WithListFolderAsync(folder => Directory.EnumerateFiles(folder, "*.shiyubk"), async () =>
            {
                Assert.Equal("还没备份过。", await AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = root.FullName }));

                var stamp = new DateTime(2026, 1, 1, 12, 0, 0);
                File.WriteAllText(Path.Combine(root.FullName, BackupName(stamp)), "old");
                File.WriteAllText(Path.Combine(root.FullName, "notes.txt"), "other");
                Assert.Equal("上次：1月1日 12:00 · 文件夹里有 1 份。",
                    await AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = root.FullName }));

                // 同步版本保持原样，供测试与兼容调用。
                Assert.Equal("上次：1月1日 12:00 · 文件夹里有 1 份。",
                    AutoBackupModule.Describe(new AppSettings { AutoBackupFolder = root.FullName }));
            });
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task DescribeAsync_runs_the_enumeration_off_the_calling_thread_and_returns_before_it_finishes()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var caller = Environment.CurrentManagedThreadId;
        var enumeratingThread = 0;
        await WithListFolderAsync(_ =>
        {
            enumeratingThread = Environment.CurrentManagedThreadId;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return [];
        }, async () =>
        {
            var stopwatch = Stopwatch.StartNew();
            var pending = AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = @"X:\slow" });
            stopwatch.Stop();
            Assert.True(stopwatch.ElapsedMilliseconds < 500, $"DescribeAsync blocked the caller for {stopwatch.ElapsedMilliseconds} ms");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(pending.IsCompleted);
            Assert.NotEqual(caller, enumeratingThread);

            release.Set();
            Assert.Equal("还没备份过。", await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        });
    }

    [Fact]
    public async Task DescribeAsync_stops_reporting_after_cancellation()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await WithListFolderAsync(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return [];
        }, async () =>
        {
            using var cancel = new CancellationTokenSource();
            var pending = AutoBackupModule.DescribeAsync(new AppSettings { AutoBackupFolder = @"X:\slow" }, cancel.Token);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            cancel.Cancel();
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        });
    }

    [Fact]
    public async Task IsDueAsync_checks_the_folder_off_the_calling_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        var enumeratingThread = 0;
        await WithListFolderAsync(_ =>
        {
            enumeratingThread = Environment.CurrentManagedThreadId;
            return [BackupName(new DateTime(2026, 1, 8, 0, 0, 0))];
        }, async () =>
        {
            var now = new DateTime(2026, 1, 10, 0, 0, 0);
            Assert.False(await AutoBackupModule.IsDueAsync(@"X:\slow", lastFailure: null, now));
            Assert.NotEqual(caller, enumeratingThread);
            Assert.True(await AutoBackupModule.IsDueAsync(@"X:\slow", lastFailure: null, new DateTime(2026, 2, 1, 0, 0, 0)));
        });

        await WithListFolderAsync(_ => throw new IOException("fixture"), async () =>
        {
            var now = new DateTime(2026, 1, 10, 0, 0, 0);
            Assert.True(await AutoBackupModule.IsDueAsync(@"X:\gone", lastFailure: null, now));
            Assert.False(await AutoBackupModule.IsDueAsync(@"X:\gone", lastFailure: now.AddHours(-2), now));
        });
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + timeoutMs;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (condition() || Environment.TickCount64 >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private static void PumpOnce()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    // Build 的视觉顺序：文件夹行、口令行、状态行；每行都是按钮 + 文字。
    private static TextBlock[] RowTexts(FrameworkElement row) =>
        [.. StaHost.Visuals<TextBlock>(row).Where(text => VisualTreeHelper.GetParent(text) is DockPanel)];

    private static Button[] RowButtons(FrameworkElement row) =>
        [.. StaHost.Visuals<Button>(row).Where(button => VisualTreeHelper.GetParent(button) is DockPanel)];

    private static string FolderTextOf(FrameworkElement row) => RowTexts(row)[0].Text;

    private static string LockTextOf(FrameworkElement row) => RowTexts(row)[1].Text;

    private static string StatusOf(FrameworkElement row) => RowTexts(row)[2].Text;

    private static Button RunNowOf(FrameworkElement row) => RowButtons(row)[2];

    [Fact]
    public Task Refresh_updates_folder_password_and_button_without_reading_the_folder() => ui.Run(() =>
    {
        var settingsRoot = Directory.CreateTempSubdirectory("shiyu-autobackup-row-");
        var folder = settingsRoot.CreateSubdirectory("backups");
        using var release = new ManualResetEventSlim();
        WithListFolder(_ =>
        {
            release.Wait(TimeSpan.FromMilliseconds(150));
            return [];
        }, () =>
        {
            try
            {
                var store = new SettingsStore(new AppSettings());
                var row = AutoBackupRow.Build(null!, store, () => null, _ => { });
                row.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.Equal("还没选文件夹。", StatusOf(row));
                Assert.False(RunNowOf(row).IsEnabled);

                store.Update(
                    s => s with { AutoBackupFolder = folder.FullName, AutoBackupPassword = "sealed" },
                    Path.Combine(settingsRoot.FullName, "settings.json"));
                row.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

                // 文件夹、口令、按钮都在 UI 线程同步更新；只有目录统计等后台。
                Assert.Equal(folder.FullName, FolderTextOf(row));
                Assert.StartsWith("已加密", LockTextOf(row));
                Assert.True(RunNowOf(row).IsEnabled);
                Assert.Equal("正在查看文件夹…", StatusOf(row));
                PumpUntil(() => StatusOf(row) == "还没备份过。", 10_000);
                Assert.Equal("还没备份过。", StatusOf(row));
            }
            finally
            {
                release.Set();
                settingsRoot.Delete(true);
            }
        });
    });

    [Fact]
    public Task Loaded_does_not_block_on_a_slow_folder_and_backfills_the_status_text() => ui.Run(() =>
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var enumeratingThread = 0;
        WithListFolder(_ =>
        {
            enumeratingThread = Environment.CurrentManagedThreadId;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return [BackupName(new DateTime(2026, 1, 1, 12, 0, 0))];
        }, () =>
        {
            var store = new SettingsStore(new AppSettings { AutoBackupFolder = @"X:\slow-backups" });
            var row = AutoBackupRow.Build(null!, store, () => null, _ => { });

            var stopwatch = Stopwatch.StartNew();
            row.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            stopwatch.Stop();
            Assert.True(stopwatch.ElapsedMilliseconds < 500, $"Loaded blocked for {stopwatch.ElapsedMilliseconds} ms");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.NotEqual(Environment.CurrentManagedThreadId, enumeratingThread);
            Assert.Equal("正在查看文件夹…", StatusOf(row));

            release.Set();
            PumpUntil(() => StatusOf(row).StartsWith("上次：", StringComparison.Ordinal), 10_000);
            Assert.Equal("上次：1月1日 12:00 · 文件夹里有 1 份。", StatusOf(row));
        });
    });

    [Fact]
    public Task An_unloaded_row_drops_a_late_folder_result_and_a_newer_refresh_wins() => ui.Run(() =>
    {
        using var firstEntered = new ManualResetEventSlim();
        using var firstRelease = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        using var secondRelease = new ManualResetEventSlim();
        var calls = 0;
        WithListFolder(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstEntered.Set();
                firstRelease.Wait(TimeSpan.FromSeconds(10));
                return [BackupName(new DateTime(2026, 1, 1, 12, 0, 0))];
            }

            secondEntered.Set();
            secondRelease.Wait(TimeSpan.FromSeconds(10));
            return [BackupName(new DateTime(2026, 2, 2, 8, 30, 0))];
        }, () =>
        {
            try
            {
                var firstStore = new SettingsStore(new AppSettings { AutoBackupFolder = @"X:\first" });
                var row = AutoBackupRow.Build(null!, firstStore, () => null, _ => { });
                row.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(10)));
                row.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                firstRelease.Set();

                // 下屏后旧结果不回写（状态停在“正在查看文件夹…”，不会被第一次的结果改写）。
                PumpOnce();
                Assert.Equal("正在查看文件夹…", StatusOf(row));

                // 另一行看另一个文件夹：第二次的结果胜出；迟到的第一次结果不能盖掉它。
                var secondStore = new SettingsStore(new AppSettings { AutoBackupFolder = @"X:\second" });
                var secondRow = AutoBackupRow.Build(null!, secondStore, () => null, _ => { });
                secondRow.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(10)));
                secondRelease.Set();
                PumpUntil(() => StatusOf(secondRow).StartsWith("上次：2月2日", StringComparison.Ordinal), 10_000);
                Assert.Equal("上次：2月2日 08:30 · 文件夹里有 1 份。", StatusOf(secondRow));
            }
            finally
            {
                firstRelease.Set();
                secondRelease.Set();
            }
        });
    });
}
