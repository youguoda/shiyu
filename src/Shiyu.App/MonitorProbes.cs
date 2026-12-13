#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

// Probe windows only: use actual HWND rectangles, not the window's intended
// WPF Left/Top. No pointer movement, key injection or display setting changes.
internal static class MonitorProbes
{
    internal static ScreenRect RectOf(Window window)
        => WindowRects.TryGet(new WindowInteropHelper(window).Handle, out var rect)
            ? rect : throw new InvalidOperationException();

    private static bool Inside(ScreenRect work, ScreenRect rect) =>
        rect.Width > 0 && rect.Height > 0 && rect.Left >= work.Left && rect.Right <= work.Right
        && rect.Top >= work.Top && rect.Bottom <= work.Bottom;

    internal static async void Run(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || DebugOverrides.ProbeDirectory is not { } directory) return;
        var stage = "enumerate";
        var log = new StringBuilder();
        var io = new PasteFixture();
        using var store = EntryStore.Open(":memory:");
        BarWindow? bar = null;
        ReverseInputWindow? reverse = null;
        PreviewWindow? preview = null;
        PreviewWindow? editor = null;
        PanelWindow? panel = null;
        BadgeWindow? badge = null;
        try
        {
            var displays = ScreenGeometry.Displays().Distinct().OrderByDescending(d => d.Left == 0 && d.Top == 0).ToList();
            if (displays.Count == 0) throw new InvalidOperationException();
            var saved = File.ReadAllBytes(AppPaths.SettingsFile);
            var data = new AppSettings { BarPinned = true, BarEdgeDock = false, BarWidth = 820, BarHeight = 940,
                PanelWidth = 1460, ReverseWidth = 1460, AutoCopyTranslation = false, PreviewOnHover = false };
            var bitmap = BitmapSource.Create(420, 240, 96, 96, PixelFormats.Bgr32, null, new byte[420 * 240 * 4], 420 * 4);
            bitmap.Freeze();
            var image = new BarCard { Id = 1, Text = "fixture", Kind = EntryKind.Image, PixelWidth = 420, PixelHeight = 240, Thumbnail = bitmap };
            bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), data, shell.FileIcons, shell.FileProbe);
            panel = new PanelWindow(shell.Hotkeys!, io, () => throw new NotSupportedException(), data);
            reverse = new ReverseInputWindow(data, () => throw new NotSupportedException(),
                new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { });
            badge = new BadgeWindow();
            preview = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
            editor = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
            foreach (var window in new Window[] { bar, panel, reverse, badge, preview, editor })
            {
                window.ShowActivated = false;
                window.IsHitTestVisible = false;
                window.Opacity = 0;
            }
            stage = "show";
            bar.Show();
            panel.Show();
            badge.Show();
            await SurfaceLayoutProbes.Settle();
            var scales = new HashSet<double>();
            log.AppendLine($"screens={displays.Count}");
            for (int i = 0; i <= displays.Count; ++i)
            {
                var which = i % displays.Count;
                var b = displays[which];
                var middle = new ScreenPoint(b.Left + b.Width / 2, b.Top + b.Height / 2);
                var work = ScreenGeometry.WorkAreaAt(middle);
                var scale = ScreenGeometry.ScaleAt(middle);
                scales.Add(scale.ScaleX);
                log.AppendLine(FormattableString.Invariant($"screen|visit={i}|index={which}|left={work.Left}|top={work.Top}|w={work.Width}|h={work.Height}|dpi={scale.ScaleX * 96:F0}"));
                var corner = new ScreenPoint(work.Right - 3, work.Bottom - 3);
                void Check(string name, bool ok) => log.AppendLine($"visit{i}.{name}={ok}");
                void CheckWindow(string name, Window window)
                {
                    var r = RectOf(window);
                    var actual = VisualTreeHelper.GetDpi(window);
                    log.AppendLine(FormattableString.Invariant($"rect|visit={i}|name={name}|left={r.Left}|top={r.Top}|w={r.Width}|h={r.Height}|dpi={actual.PixelsPerInchX:F0}"));
                    Check(name, window.IsVisible && Inside(work, r) && Math.Abs(actual.DpiScaleX - scale.ScaleX) < .01);
                }

                stage = $"overlays{i}";
                bar.ProbeAt(corner);
                panel.ProbeAt(corner);
                badge.ProbeAt(corner);
                reverse.ProbeAt(corner);
                await SurfaceLayoutProbes.Settle();
                CheckWindow("bar", bar);
                CheckWindow("panel", panel);
                CheckWindow("badge", badge);
                CheckWindow("reverse", reverse);
                var barRect = RectOf(bar);
                var badgeRect = RectOf(badge);
                var expectedWidth = Math.Min(820, Math.Max(320, Math.Floor(work.Width / scale.ScaleX / 2)));
                Check("barSize", Math.Abs(barRect.Width - expectedWidth * scale.ScaleX) <= 2
                    && Math.Abs(barRect.Height - Math.Min(940 * scale.ScaleY, work.Height)) <= 2);
                Check("preferred", bar.BarWidth == 820 && bar.BarHeight == 940);
                Check("badgeOffset", Math.Abs(corner.X - badgeRect.Right - BadgePlacement.CursorOffset) <= 2
                    && Math.Abs(corner.Y - badgeRect.Bottom - BadgePlacement.CursorOffset) <= 2);
                Check("reverseWidth", Math.Abs(RectOf(reverse).Width - Math.Min(1460 * scale.ScaleX, work.Width)) <= 2);
                Check("panelWidth", Math.Abs(RectOf(panel).Width - Math.Min(1460 * scale.ScaleX, work.Width)) <= 2);
                var topLeft = new ScreenPoint(work.Left + 1, work.Top + 1);
                bar.ProbeAt(topLeft);
                panel.ProbeAt(topLeft);
                badge.ProbeAt(topLeft);
                reverse.Hide();
                reverse.ProbeAt(topLeft);
                await SurfaceLayoutProbes.Settle();
                Check("origin", new Window[] { bar, panel, badge, reverse }.All(w => Inside(work, RectOf(w)))
                    && Math.Abs(RectOf(bar).Left - topLeft.X) <= 1 && Math.Abs(RectOf(bar).Top - topLeft.Y) <= 1);
                var overflow = new ScreenPoint(work.Left + 96, work.Bottom - 110);
                TransientWindow.MoveTo(new WindowInteropHelper(panel).Handle, overflow, ZBand.Topmost);
                TransientWindow.MoveTo(new WindowInteropHelper(reverse).Handle, overflow, ZBand.Topmost);
                panel.ProbeMonitorDrop();
                reverse.ProbeMonitorDrop();
                await SurfaceLayoutProbes.Settle();
                Check("reflow", Inside(work, RectOf(panel)) && Inside(work, RectOf(reverse)));
                stage = $"preview{i}";
                var anchor = new ScreenRect(middle.X - 200, middle.Y, middle.X, middle.Y + 50);
                if (i == 0)
                {
                    preview.ShowFor(image, anchor, false, ZBand.Topmost);
                    preview.Opacity = 0;
                    preview.ProbeClickPin();
                    editor.ShowFor(new BarCard { Id = 2, Text = "original", Kind = EntryKind.Text }, anchor, false, ZBand.Topmost);
                    editor.ShowFor(new BarCard { Id = 3, Text = "fixture", Kind = EntryKind.Text },
                        new ScreenRect(middle.X, middle.Y + 80, middle.X + 200, middle.Y + 100), true, ZBand.Topmost);
                    editor.Opacity = 0;
                    editor.ProbeClickPin();
                    editor.ProbeSetDraft("draft");
                }
                else
                {
                    var to = new ScreenPoint(work.Left + 32, work.Top + 60);
                    TransientWindow.MoveTo(new WindowInteropHelper(preview).Handle, to, ZBand.Topmost);
                    await SurfaceLayoutProbes.Settle();
                    preview.ProbeMonitorDrop();
                    await SurfaceLayoutProbes.Settle();
                }
                var draftAt = new ScreenPoint(work.Left + 28, work.Top + 18);
                TransientWindow.MoveTo(new WindowInteropHelper(editor).Handle, draftAt, ZBand.Topmost);
                editor.ProbeMonitorDrop();
                var before = preview.ProbeDisplayedPixels();
                Check("drop", preview.ProbePinned && Inside(work, RectOf(preview))
                    && Math.Abs(before.Width - 420) <= 2 && Math.Abs(before.Height - 240) <= 2);
                preview.ProbeLocalWheel(preview.ProbeImageCenterOnScreen, 120);
                await Task.Delay(120);
                await SurfaceLayoutProbes.Settle();
                Check("wheel", Inside(work, RectOf(preview)) && Math.Abs(preview.ProbeDisplayedPixels().Width - 525) <= 2);
                await preview.ProbeDoubleClickAsync(localInput: true);
                await SurfaceLayoutProbes.Settle();
                Check("square", preview.ProbeSquare && Inside(work, RectOf(preview)));
                await preview.ProbeDoubleClickAsync(localInput: true);
                await SurfaceLayoutProbes.Settle();
                CheckWindow("preview", preview);
                var pixels = preview.ProbeDisplayedPixels();
                Check("oneToOne", !preview.ProbeSquare && Math.Abs(pixels.Width - 420) <= 2 && Math.Abs(pixels.Height - 240) <= 2);
                var draft = RectOf(editor);
                Check("draft", editor.ProbePinned && editor.HasEditedText && editor.ProbeDraftTextIs("draft")
                    && Inside(work, draft) && Math.Abs(draft.Left - draftAt.X) <= 1 && Math.Abs(draft.Top - draftAt.Y) <= 1);
                stage = $"dock{i}";
                var restart = await bar.ProbeMonitorDock(data, work, Check, log);
                var fresh = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), restart, shell.FileIcons, shell.FileProbe)
                    { IsHitTestVisible = false, Opacity = 0 };
                try
                {
                    fresh.ShowDocked();
                    await SurfaceLayoutProbes.Settle();
                    Check("restart", fresh.IsVisible && !fresh.IsActive && !fresh.ProbeDockExpanded()
                        && Math.Abs(RectOf(fresh).Left - work.Left - 80) <= 1
                        && Math.Abs(RectOf(fresh).Bottom - work.Top - 3 * scale.ScaleY) <= 1
                        && fresh.BarWidth == 820 && fresh.BarHeight == 940);
                }
                finally { fresh.Close(); }
                reverse.Hide();
            }
            log.AppendLine($"mixed={scales.Count > 1}");
            log.AppendLine($"isolated={saved.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)) && io.Pastes == 0 && io.Writes == 0 && store.Count() == 0}");
        }
        catch (Exception failure)
        {
            // expected: no stack, pointer position or desktop contents in the report.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            bar?.Close();
            panel?.CloseForGood();
            reverse?.CloseForGood();
            badge?.CloseForGood();
            preview?.Close();
            editor?.ProbeSetDraft("fixture");
            editor?.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(directory, "monitors.log"), log.ToString());
        }
    }
}

internal partial class BarWindow
{
    internal void ProbeAt(ScreenPoint point) => PlaceBeside(BarPlacement.Pointer(point));

    internal async Task<AppSettings> ProbeMonitorDock(AppSettings data, ScreenRect work, Action<string, bool> check, StringBuilder log)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var x = work.Left + 80;
        TransientWindow.MoveTo(handle, new ScreenPoint(x, work.Top), ZBand.Topmost);
        await SurfaceLayoutProbes.Settle();
        ApplyEdgeDockAfterDrag(MonitorProbes.RectOf(this));
        check("off", !_edgeCollapsed && !_settings.BarEdgeDock && MonitorProbes.RectOf(this).Top == work.Top);
        ApplySettings(data with { BarEdgeDock = true });
        await SurfaceLayoutProbes.Settle();
        var r = MonitorProbes.RectOf(this);
        var strip = Math.Round(3 * ScreenGeometry.ScaleAt(new ScreenPoint(x, work.Top)).ScaleY);
        log.AppendLine($"dock|left={r.Left}|top={r.Top}|bottom={r.Bottom}|height={r.Height}|edge={_edgeCollapsed}");
        check("strip", _edgeCollapsed && Math.Abs(r.Bottom - work.Top - strip) <= 1);
        var (left, top) = SavedPosition();
        var restart = _settings with { BarLeft = left, BarTop = top, BarWidth = BarWidth, BarHeight = BarHeight };
        RestoreFromDock(animate: false);
        await SurfaceLayoutProbes.Settle();
        var expanded = MonitorProbes.RectOf(this);
        check("expand", !_edgeCollapsed && expanded.Top == work.Top && expanded.Left == x && expanded.Bottom <= work.Bottom);
        // Real window, synthetic neighbour. The hidden content must not wind up there.
        CollapseIntoStrip(handle, expanded, [new ScreenRect(work.Left, work.Top - 900, work.Right, work.Top)]);
        await SurfaceLayoutProbes.Settle();
        var compact = MonitorProbes.RectOf(this);
        check("stacked", _compactStrip && !Shell.Child.IsVisible && compact.Top == work.Top
            && Math.Abs(compact.Height - strip) <= 1 && BarHeight == data.BarHeight);
        ApplySettings(data);
        await SurfaceLayoutProbes.Settle();
        check("unstack", !_edgeCollapsed && Shell.Child.IsVisible && MonitorProbes.RectOf(this) == expanded);
        return restart;
    }
}

internal partial class PreviewWindow
{
    internal void ProbeMonitorDrop() => FinishWorkbenchDrag(true);
}

public partial class PanelWindow
{
    internal void ProbeAt(ScreenPoint point) => MoveBeside(point);
    internal void ProbeMonitorDrop() => FinishPanelDrag(true);
}

public partial class BadgeWindow
{
    internal void ProbeAt(ScreenPoint point) => MoveBeside(point);
}

internal partial class ReverseInputWindow
{
    internal void ProbeAt(ScreenPoint point) => OpenAt(point);
    internal void ProbeMonitorDrop() => KeepWhereDragged();
}
#endif
