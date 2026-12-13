#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal partial class PreviewWindow
{
    // Compare a screen-sized WPF rendering with known pixels, not the decode
    // dimensions or the production zoom formula. No mouse or clipboard input.
    internal static async void ProbeLongImages(AppShell shell)
    {
        const int length = 16_384, breadth = 256;
        var log = new StringBuilder();
        var panel = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
        var paths = new List<string>();
        var stage = "init";
        var anchor = new ScreenRect(100, 100, 340, 180);
        var scale = ScreenGeometry.ScaleAt(new ScreenPoint(100, 100));
        void Show(BarCard card) => panel.ShowFor(card, anchor, false, ZBand.Topmost);
        void Check(string name, bool ok) => log.AppendLine($"{name}={ok}");
        async Task Settle()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            panel.UpdateLayout();
        }

        try
        {
            foreach (var vertical in new[] { true, false })
            {
                var name = vertical ? "tall" : "wide";
                stage = name;
                var w = vertical ? breadth : length;
                var h = vertical ? length : breadth;
                var png = await Task.Run(() => StripeImage(w, h, vertical));
                var path = shell.Images.Save(png, DateTimeOffset.UtcNow);
                paths.Add(path);
                var card = new BarCard
                {
                    Id = vertical ? 7001 : 7002, Kind = EntryKind.Image, Text = name,
                    PixelWidth = w, PixelHeight = h, OriginalPath = path, HasOriginal = true,
                };
                Show(card);
                for (var i = 0; i < 100 && panel.ImageHost.Source is null; i++) await Task.Delay(25);
                await Settle();
                Check($"{name}Fit", panel.ImageHost.Source is BitmapSource fit && Math.Max(fit.PixelWidth, fit.PixelHeight) < length);
                await panel.ProbeDoubleClickAsync(localInput: true);
                await Settle();
                var square = panel.ProbeSquare;
                await panel.ProbeDoubleClickAsync(localInput: true);
                await Settle();
                var size = panel.ProbeDisplayedPixels();
                log.AppendLine(FormattableString.Invariant(
                    $"size|kind={name}|width={size.Width:F2}|height={size.Height:F2}|scale={scale.Item1:F2}"));
                Check($"{name}Size", square && !panel.ProbeSquare
                    && Math.Abs(size.Width - w) <= 2 && Math.Abs(size.Height - h) <= 2);
                var viewport = (FrameworkElement)panel.ImageHost.Parent;
                var shortEdge = vertical ? viewport.ActualWidth * scale.Item1 : viewport.ActualHeight * scale.Item2;
                Check($"{name}Viewport", shortEdge >= breadth - 2);

                var bounded = true;
                foreach (var (part, delta, red) in new[] { ("Center", 0, 120), ("End", -length, 200), ("Start", length, 40) })
                {
                    stage = name + part;
                    panel.PanImage(new Vector(delta, delta));
                    var start = Environment.TickCount64;
                    var edges = 0;
                    var colors = "";
                    for (var i = 0; i < 30; i++)
                    {
                        await Task.Delay(50);
                        await Settle();
                        edges = panel.ProbeEdges(vertical, red, out colors);
                        if (edges == 63) break;
                    }
                    var port = (FrameworkElement)panel.ImageHost.Parent;
                    log.AppendLine(FormattableString.Invariant(
                        $"sample|area={stage}|edges={edges}|wait={Environment.TickCount64 - start}|base={panel.ProbeSourcePixels}|port={port.ActualWidth:F1}x{port.ActualHeight:F1}|tile={panel.ImageHost.Region}|pixels={colors}"));
                    var from = panel.ImageHost.TranslatePoint(default, viewport);
                    var to = panel.ImageHost.TranslatePoint(new Point(panel.ImageHost.ActualWidth, panel.ImageHost.ActualHeight), viewport);
                    var first = vertical ? from.Y : from.X;
                    var end = vertical ? to.Y : to.X;
                    var extent = vertical ? viewport.ActualHeight : viewport.ActualWidth;
                    var error = part switch
                    {
                        "Center" => (first + end - extent) / 2,
                        "End" => end - extent,
                        _ => first,
                    };
                    Check(stage, edges == 63 && Math.Abs(error) <= 2);
                    bounded &= panel.ImageHost.Region is { } tile && (long)tile.Width * tile.Height * 4 <= 32 * 1024 * 1024
                        && (long)tile.Width * tile.Height < (long)w * h / 2
                        && panel.ImageHost.Source is BitmapSource overview
                        && (long)overview.PixelWidth * overview.PixelHeight * 4 <= 8 * 1024 * 1024;
                    if (part == "Center")
                    {
                        var previous = panel.ImageHost.Region;
                        panel.PanImage(new Vector(-20, -20));
                        Check($"{name}Reuse", previous is not null && previous == panel.ImageHost.Region
                            && panel._detailRequest is null && panel._detailIdle is not { IsEnabled: true }
                            && panel.ProbeEdges(vertical, 120, out _) == 63);
                    }
                }
                Check($"{name}Bounded", bounded);

                // Show the other end without access to the original, as can
                // happen during cleanup. Never leave the previous crop on it.
                shell.Images.Delete(path);
                panel.PanImage(new Vector(-length, -length));
                for (var i = 0; i < 80 && (panel._detailIdle is { IsEnabled: true } || panel._detailRequest is not null); i++)
                    await Task.Delay(25);
                Check($"{name}Missing", panel.ImageHost.Region is null && panel.ImageHost.Source is not null
                    && panel._detailRequest is null && panel._detailIdle is not { IsEnabled: true }
                    && panel.ProbeEdges(vertical, 40, out _) != 63);
                panel.EnterSquare();
                await Settle();
                Check($"{name}Square", panel.ProbeSquare && panel.ImageHost.Region is null && panel._detailRequest is null);
                panel.LeaveSquare();
                panel.SetZoom(panel._fitZoom, null);
                await Settle();
                Check($"{name}Reset", !panel._square && panel._overflow == 1 && panel.ImageHost.Region is null
                    && panel.ProbeEdges(vertical, 120, out _) != 63);
                // Hold the decoder to make the switch occur during a real
                // pending request, rather than merely before its timer fires.
                if (!await DetailSlot.WaitAsync(TimeSpan.FromSeconds(4))) throw new TimeoutException();
                CancellationToken pending = default;
                try
                {
                    panel.SetZoom(1, null);
                    for (var i = 0; i < 80 && panel._detailRequest is null; i++) await Task.Delay(25);
                    pending = panel._detailRequest?.Token ?? default;
                    panel.PanImage(new Vector(-20, -20));
                    Check($"{name}PendingReuse", pending.CanBeCanceled && !pending.IsCancellationRequested
                        && panel._detailRequest?.Token == pending && panel._detailIdle is not { IsEnabled: true });
                    Show(new BarCard { Id = card.Id + 100, Kind = EntryKind.Text, Text = "next" });
                }
                finally { DetailSlot.Release(); }
                await Task.Delay(150);
                await Settle();
                Check($"{name}Switch", pending.IsCancellationRequested && panel.TextHost.IsVisible &&
                    panel.TextBody.Text == "next" && panel.ImageHost.Source is null && panel.ImageHost.Region is null);
            }
        }
        catch (Exception failure)
        {
            // expected: report the failed step, not the image or path.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            panel.Close();
            foreach (var path in paths) shell.Images.Delete(path);
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "preview-detail.log"), log.ToString());
        }
    }

    private static byte[] StripeImage(int w, int h, bool vertical)
    {
        var data = new byte[w * h * 4];
        var side = Math.Max(w, h);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var axis = vertical ? y : x;
            var i = (y * w + x) * 4;
            data[i + 1] = (byte)((axis % 2) * 255);
            data[i + 2] = (byte)(axis < side / 3 ? 40 : axis >= 2 * side / 3 ? 200 : 120);
            data[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, data, w * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private int ProbeEdges(bool vertical, int red, out string colors)
    {
        colors = "no-space";
        var viewport = (FrameworkElement)ImageHost.Parent;
        var dpi = VisualTreeHelper.GetDpi(viewport);
        var width = (int)Math.Round(viewport.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Round(viewport.ActualHeight * dpi.DpiScaleY);
        if (width < (vertical ? 1 : 64) || height < (vertical ? 64 : 1)) return -1;
        // Take the actual window content, including the header/padding offset
        // and viewport clipping, then sample the middle 64 physical pixels.
        var at = viewport.TranslatePoint(new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), Root);
        var x = (int)Math.Floor(at.X * dpi.DpiScaleX);
        var y = (int)Math.Floor(at.Y * dpi.DpiScaleY);
        var area = vertical ? new Int32Rect(x, y - 32, 1, 64) : new Int32Rect(x - 32, y, 64, 1);
        var rendered = new RenderTargetBitmap((int)Math.Ceiling(Root.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(Root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rendered.Render(Root);
        var pixels = new byte[64 * 4];
        rendered.CopyPixels(area, pixels, area.Width * 4, 0);
        var offset = ImageHost.TranslatePoint(default, viewport);
        colors = FormattableString.Invariant($"{Convert.ToHexString(pixels.AsSpan(0, 12))}@{offset.X * dpi.DpiScaleX:F3},{offset.Y * dpi.DpiScaleY:F3}");
        var edges = 0;
        for (var i = 4; i < pixels.Length; i += 4)
            if (Math.Abs(pixels[i + 2] - red) <= 2 && Math.Abs(pixels[i + 1] - pixels[i - 3]) >= 240) edges++;
        return edges;
    }
}
#endif
