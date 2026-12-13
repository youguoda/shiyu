#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

public partial class App
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);

    private sealed class MemoryMonitor : IClipboardMonitor
    {
        public event Action<ClipboardSnapshot>? Changed;
        internal void Copy(ClipboardSnapshot snapshot) => Changed?.Invoke(snapshot);
    }

    // A WPF preview stress test, a closed-window control, and a fixed-rate
    // recording test have different workloads. Never pool their samples.
    private async void Soak()
    {
        if (_shell is not { IsProbe: true, Clipboard: null, Pipeline: null } shell ||
            !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard ||
            DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = Path.Combine(directory, "soak.log");
        var load = DebugOverrides.ProbeText;
        var minutes = DebugOverrides.SoakMinutes;
        var render = System.Windows.Media.RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly
            ? "software" : "default";
        File.WriteAllText(log, $"soak|load={load}|render={render}|minutes={minutes}{Environment.NewLine}");
        void Line(string text) => File.AppendAllText(log, text + Environment.NewLine);
        try
        {
            if (minutes == 0 || load is not ("mixed" or "idle" or "copies") || shell.Store.Count() != 17)
                throw new InvalidOperationException("invalid-soak-setup");

            var monitor = new MemoryMonitor();
            using var pipeline = load == "copies"
                ? new ClipboardPipeline(monitor, shell.Store, TimeProvider.System, shell.Exclusions, shell.Images)
                    { OfferBadges = false, Pause = shell.Recording.Pause }
                : null;
            var image = Path.Combine(directory, "images", "probe-image-03.png");
            var bar = load == "mixed" ? BarWindow.ProbeOpenForSoak(shell) : null;
            await Task.Delay(800);

            using var process = Process.GetCurrentProcess();
            var random = new Random(20261023);
            int cycle = 0, previews = 0, texts = 0, images = 0, files = 0;
            var clock = Stopwatch.StartNew();
            void Sample(int index)
            {
                process.Refresh();
                var gdi = GetGuiResources(process.Handle, 0);
                var user = GetGuiResources(process.Handle, 1);
                var entries = shell.Store.Count();
                var activity = bar is null ? "" : $"|previews={previews}|translations={shell.Store.CountTranslationLog()}";
                Line(FormattableString.Invariant(
                    $"sample|index={index}|ms={clock.ElapsedMilliseconds}|ws={process.WorkingSet64}|priv={process.PrivateMemorySize64}|gc={GC.GetTotalMemory(false)}|cpuMs={(long)process.TotalProcessorTime.TotalMilliseconds}|handles={process.HandleCount}|threads={process.Threads.Count}|gdi={gdi}|user={user}|entries={entries}|text={texts}|image={images}|files={files}{activity}"));
            }

            async Task Until(int dueMs)
            {
                for (long delay; (delay = dueMs - clock.ElapsedMilliseconds) > 0;)
                    await Task.Delay((int)delay);
                // No burst of backfilled copies after a stall or sleep.
                if (clock.ElapsedMilliseconds - dueMs > 2000) throw new TimeoutException("missed-soak-slot");
            }

            Sample(0);
            for (var index = 1; index <= minutes * 2; index++)
            {
                var due = index * 30000;
                if (pipeline is not null)
                {
                    // Each 30 s interval has three different inputs. No real
                    // clipboard, global keyboard, mouse or foreground window.
                    var source = $"soak-{index}";
                    await Until(due - 30000);
                    monitor.Copy(new ClipboardSnapshot(source, "probe", false));
                    if (shell.Store.MostRecent() is not { Kind: EntryKind.Text } text || text.Text != source)
                        throw new InvalidOperationException("text-not-recorded");
                    texts++;
                    await Until(due - 20000);
                    monitor.Copy(new ClipboardSnapshot("", "probe", false)
                        { Image = WindowsClipboardImage.ProbePng(await File.ReadAllBytesAsync(image)) });
                    await pipeline.Idle.WaitAsync(TimeSpan.FromSeconds(8));
                    if (shell.Store.MostRecent() is not { Kind: EntryKind.Image } picture ||
                        shell.Store.Get(picture.Id) is not { HasOriginal: true, ThumbnailPng.Length: > 0, ImageWidth: 900, ImageHeight: 300 })
                        throw new InvalidOperationException("image-not-recorded");
                    images++;
                    await Until(due - 10000);
                    monitor.Copy(new ClipboardSnapshot("", "probe", false) { Files = [image] });
                    if (shell.Store.MostRecent() is not { Kind: EntryKind.Files, Files: [var path] } || path != image)
                        throw new InvalidOperationException("files-not-recorded");
                    files++;
                }
                else if (bar is not null)
                {
                    while (clock.ElapsedMilliseconds < due)
                    {
                        cycle++;
                        shell.Store.Append($"soak-cycle-{cycle} " + new string('占', 40 + random.Next(80)), "probe", DateTimeOffset.UtcNow);
                        if (cycle % 25 == 0)
                            shell.TranslationLog.Log($"soak-original-{cycle}", $"soak-translated-{cycle}", TranslationOrigin.Panel, "标准");
                        if (cycle % 5 == 0)
                        {
                            var cards = bar.ProbeSoakCards();
                            if (!bar.IsVisible || bar.IsActive || cards.Count == 0 ||
                                !await bar.ProbeShowPreviewForAsync(cards[cycle % cards.Count]))
                                throw new InvalidOperationException("preview-not-ready");
                            await Task.Delay(300);
                            bar.ProbeSoakTakeDown();
                            await Task.Delay(200);
                            previews++;
                        }
                        await Task.Delay(250);
                    }
                }
                await Until(due);
                Sample(index);
            }
        }
        catch (Exception failure)
        {
            // expected: never log clipboard content or user paths.
            Line($"error|type={failure.GetType().Name}|at={failure.TargetSite?.Name}");
        }
        Line("done");
        Shutdown();
    }
}

internal partial class BarWindow
{
    internal static BarWindow ProbeOpenForSoak(AppShell shell)
    {
        // No keystrokes or system clipboard ports, even if the test desktop
        // is no longer unattended. Keep the normal store refresh path.
        var io = new PasteFixture();
        var settings = shell.Settings with { BarPinned = true, BarEdgeDock = false };
        var bar = new BarWindow(shell.Store, shell.Icons, io, new SelectionCapture(io), settings,
            shell.FileIcons, shell.FileProbe) { ShowActivated = false, IsHitTestVisible = false, Topmost = false };
        bar.LoadForShow();
        bar.ProbeAt(new ScreenPoint(80, 80));
        bar.EnsurePreview().IsHitTestVisible = false;
        bar.Show();
        return bar;
    }
}
#endif
