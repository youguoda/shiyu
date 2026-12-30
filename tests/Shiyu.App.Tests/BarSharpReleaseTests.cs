using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// B2（离屏回收 sharp 位图）：卡片滚出视口（容器回收）时释放按屏幕像素解码的原图并作废在途
/// 请求；回到视口由 RequestSharpImage 重新排队；旧请求的迟到结果不会把已释放的位图挂回来。
/// </summary>
[Collection(nameof(StaHost))]
public sealed class BarSharpReleaseTests(StaHost ui)
{
    private sealed class NoInput : IHistoryClipboard, ICapturePlatform
    {
        public uint SequenceNumber() => throw new InvalidOperationException();
        public uint ClipboardSequenceNumber() => throw new InvalidOperationException();
        public string? ReadClipboardText() => throw new InvalidOperationException();
        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public ClipboardBackup? Backup() => throw new InvalidOperationException();
        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool OwnsClipboard() => throw new InvalidOperationException();
        public void SendCopyKeystroke() => throw new InvalidOperationException();
        public void SendPasteKeystroke() => throw new InvalidOperationException();
        public bool ModifiersHeld() => throw new InvalidOperationException();
        public void Wait(TimeSpan duration) => throw new InvalidOperationException();
        public bool SetText(string text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    private static BitmapSource FrozenBitmap(int width = 8, int height = 8)
    {
        var pixels = new byte[width * height * 4];
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Png(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x80;
            pixels[i + 1] = 0x40;
            pixels[i + 2] = 0x20;
            pixels[i + 3] = 0xFF;
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Pumps the STA dispatcher until <paramref name="done"/> turns true or the timeout elapses.</summary>
    private static bool PumpUntil(Func<bool> done, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!done() && Environment.TickCount64 < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }

        return done();
    }

    private static void PumpFor(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }

    private static string WriteOriginal(int width, int height)
    {
        var directory = Path.Combine(Path.GetTempPath(), "shiyu-bar-sharp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "original.png");
        File.WriteAllBytes(path, Png(width, height));
        return path;
    }

    private sealed record BarHarness(BarWindow Bar, EntryStore Store, string Original, string? TempDirectory) : IDisposable
    {
        public void Dispose()
        {
            try { Bar.Close(); } catch (InvalidOperationException) { /* expected: window may already be closed */ }
            Store.Dispose();
            if (TempDirectory is { } directory)
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { /* expected: best-effort temp cleanup */ }
            }
        }
    }

    private static BarHarness OpenBar(int width, int height)
    {
        var io = new NoInput();
        var store = EntryStore.Open(":memory:");
        var original = WriteOriginal(width, height);
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io), new(), new FileTypeIcons());
        return new BarHarness(bar, store, original, Path.GetDirectoryName(original));
    }

    private static BarCard ImageCard(EntryStore store, string originalPath, int width, int height, byte[]? storedThumbnail = null)
    {
        var entry = store.AppendImage(
            $"图片 {width}×{height}", Png(320, 200), originalPath, "probe-paint", DateTimeOffset.Now, width, height);
        return new BarCard
        {
            Id = entry.Id,
            Kind = EntryKind.Image,
            Text = entry.Text,
            ImageHeight = 120,
            PixelWidth = width,
            PixelHeight = height,
            OriginalPath = originalPath,
            HasOriginal = true,
            StoredThumbnailPng = storedThumbnail ?? Png(320, 200),
        };
    }

    [Fact]
    public Task Releasing_a_card_drops_its_sharp_bitmap_and_a_new_request_gets_a_new_epoch() => ui.Run(() =>
    {
        var card = new BarCard { Text = "picture", Kind = EntryKind.Image, StoredThumbnailPng = Png(8, 8) };
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);

        var first = card.BeginSharp();
        Assert.True(card.SharpRequested);
        Assert.True(card.AwaitsSharp(first));
        Assert.True(card.LandSharp(first, FrozenBitmap()));
        Assert.True(card.IsSharp);
        Assert.NotNull(card.Thumbnail);
        Assert.False(card.AwaitsSharp(first + 1));

        card.ReleaseSharp();
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);
        Assert.Null(card.Thumbnail);
        // 旧请求的迟到结果不能再落进已释放的卡。
        Assert.False(card.AwaitsSharp(first));
        Assert.False(card.LandSharp(first, FrozenBitmap()));
        Assert.Null(card.Thumbnail);

        var second = card.BeginSharp();
        Assert.NotEqual(first, second);
        Assert.True(card.AwaitsSharp(second));
        Assert.False(card.AwaitsSharp(first));
        Assert.True(card.LandSharp(second, FrozenBitmap()));
        Assert.True(card.IsSharp);
    });

    [Fact]
    public Task Releasing_a_card_with_only_its_thumbnail_drops_the_bitmap_but_keeps_it_restorable() => ui.Run(() =>
    {
        var card = new BarCard { Text = "picture", Kind = EntryKind.Image, StoredThumbnailPng = Png(8, 8) };
        var thumbnail = FrozenBitmap();
        card.Thumbnail = thumbnail;
        Assert.True(card.HasStoredThumbnail);

        card.ReleaseSharp();

        // 10WH 懒解码：有存储缩略图的卡离屏回收时连缩略图位图和压缩字节缓存一起放掉，
        // 但「数据库里有缩略图」这个事实留着，回到视口可经 RequestSharpImage 重新取字节恢复。
        Assert.Null(card.Thumbnail);
        Assert.Null(card.StoredThumbnailPng);
        Assert.True(card.HasStoredThumbnail);
        Assert.True(card.NeedsThumbnailPlaceholder);
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);
    });

    [Fact]
    public Task A_card_without_a_stored_thumbnail_keeps_its_sharp_bitmap_on_release() => ui.Run(() =>
    {
        var card = new BarCard { Text = "picture", Kind = EntryKind.Image };
        var sharp = FrozenBitmap();
        card.BeginSharp();
        Assert.True(card.LandSharp(card.SharpEpoch, sharp));

        // 没有存储缩略图可退回时（旧库/无缩略图字节），宁可不释放，也不让卡片再上屏空着。
        card.ReleaseSharp();
        Assert.True(card.IsSharp);
        Assert.Same(sharp, card.Thumbnail);
        Assert.True(card.SharpRequested);
        Assert.False(card.NeedsThumbnailPlaceholder);
    });

    [Fact]
    public Task A_failed_original_decode_falls_back_to_the_stored_thumbnail_without_marking_sharp() => ui.Run(() =>
    {
        var card = new BarCard { Text = "picture", Kind = EntryKind.Image };
        var thumbnail = FrozenBitmap();
        var epoch = card.BeginSharp();

        Assert.True(card.LandThumbnail(epoch, thumbnail));
        Assert.Same(thumbnail, card.Thumbnail);
        Assert.False(card.IsSharp);
        Assert.True(card.SharpRequested);
        // 释放只丢 sharp 位图：兜底缩略图继续当占位。
        card.ReleaseSharp();
        Assert.Same(thumbnail, card.Thumbnail);
        Assert.False(card.SharpRequested);
    });

    /// <summary>调用 ListBox 的 protected 容器回收钩子（真实虚拟化面板回收容器时走的那一个）。</summary>
    private static void Recycle(BarCardsList list, DependencyObject element, object item)
        => typeof(BarCardsList)
            .GetMethod("ClearContainerForItemOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(list, [element, item]);

    [Fact]
    public Task Recycling_a_container_releases_the_card_sharp_bitmap() => ui.Run(() =>
    {
        var list = new BarCardsList();
        var container = new BarCardContainer();
        var cards = Enumerable.Range(1, 40)
            .Select(i =>
            {
                var card = new BarCard
                {
                    Id = i, Kind = EntryKind.Image, Text = $"picture {i}", ImageHeight = 100,
                    StoredThumbnailPng = Png(8, 8),
                };
                card.BeginSharp();
                card.LandSharp(card.SharpEpoch, FrozenBitmap(16, 16));
                return card;
            })
            .ToList();

        // 模拟容器被回收并转给另一行：原卡释放 sharp 位图并作废在途请求，新卡不受影响。
        container.DataContext = cards[0];
        var recycled = cards[0];
        Recycle(list, container, recycled);

        Assert.False(recycled.IsSharp);
        Assert.Null(recycled.Thumbnail);
        Assert.False(recycled.SharpRequested);
        // 其余仍在屏上的卡不被误伤。
        Assert.All(cards.Skip(1), card => Assert.True(card.IsSharp));

        // 同一容器再次拿到原卡（滚回视口）：DataContext 仍指向它，PrepareTray 会重新请求；
        // 这里只验证回收钩子对非图片卡/重复回收是幂等的。
        var text = new BarCard { Id = 99, Kind = EntryKind.Text, Text = "word" };
        Recycle(list, container, text);
        Assert.Null(text.Thumbnail);
        Assert.False(text.IsSharp);
        Recycle(list, container, recycled);
        Assert.False(recycled.IsSharp);
    });

    [Fact]
    public Task Requesting_a_sharp_image_decodes_at_screen_pixels_and_re_requesting_after_release_decodes_again() => ui.Run(() =>
    {
        using var harness = OpenBar(800, 500);
        var card = ImageCard(harness.Store, harness.Original, 800, 500);
        var (boxWidth, scale) = (harness.Bar.ActualWidth > 0 ? harness.Bar.ActualWidth : harness.Bar.Width,
            VisualTreeHelper.GetDpi(harness.Bar).DpiScaleX);
        var expected = CardImageFit.DecodeWidth(800, 500, boxWidth, card.ImageHeight, scale);

        harness.Bar.RequestSharpImage(card);
        Assert.True(PumpUntil(() => card.IsSharp), "sharp decode did not land");
        var sharp = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(expected, sharp.PixelWidth);
        Assert.True(card.SharpRequested);

        // 容器回收：离屏释放位图并作废请求。
        card.ReleaseSharp();
        Assert.Null(card.Thumbnail);
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);

        // 回到视口：PrepareTray → RequestSharpImage 重新排队，重新拿到 sharp。
        harness.Bar.RequestSharpImage(card);
        // 先同步补回存储的缩略图当占位（不空着等后台解码）。
        var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(320, placeholder.PixelWidth);
        Assert.False(card.IsSharp);
        Assert.True(card.SharpRequested);
        Assert.True(PumpUntil(() => card.IsSharp), "re-requested sharp decode did not land");
        var again = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(expected, again.PixelWidth);
    });

    [Fact]
    public Task A_released_card_whose_original_expired_restores_the_thumbnail_when_it_returns_to_view() => ui.Run(() =>
    {
        using var harness = OpenBar(800, 500);
        var card = ImageCard(harness.Store, harness.Original, 800, 500);
        harness.Bar.RequestSharpImage(card);
        Assert.True(PumpUntil(() => card.IsSharp), "sharp decode did not land");
        card.ReleaseSharp();
        Assert.Null(card.Thumbnail);

        // 离屏期间后台探针或保留期把原图改了：HasOriginal=false（master 上可写）。
        card.HasOriginal = false;
        harness.Bar.RequestSharpImage(card);

        // 不再排队 sharp，但立刻补回存储缩略图，回到视口不是占位色块。
        Assert.False(card.SharpRequested);
        var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(320, placeholder.PixelWidth);
        Assert.False(card.IsSharp);
    });

    [Fact]
    public Task Requesting_a_sharp_image_for_a_card_without_a_stored_thumbnail_simply_queues() => ui.Run(() =>
    {
        using var harness = OpenBar(800, 500);
        var card = new BarCard
        {
            Id = 1,
            Kind = EntryKind.Image,
            Text = "picture",
            ImageHeight = 120,
            PixelWidth = 800,
            PixelHeight = 500,
            OriginalPath = harness.Original,
            HasOriginal = true,
        };
        harness.Bar.RequestSharpImage(card);
        Assert.True(PumpUntil(() => card.IsSharp), "sharp decode did not land");
        Assert.NotNull(card.Thumbnail);
        // 没有可退回的占位：释放时保留 sharp 位图，不会把卡片清空。
        card.ReleaseSharp();
        Assert.True(card.IsSharp);
        Assert.NotNull(card.Thumbnail);
    });

    [Fact]
    public Task Skipping_the_sharp_request_still_lazily_restores_the_placeholder() => ui.Run(() =>
    {
        using var harness = OpenBar(800, 500);
        var card = ImageCard(harness.Store, harness.Original, 800, 500);
        // 原图已不在：不排队、不标记 SharpRequested，但懒解码的 240px 占位应已从数据库
        // 存储的缩略图同步补上（不能空成占位色块）。
        card.HasOriginal = false;
        Assert.Null(card.Thumbnail);
        harness.Bar.RequestSharpImage(card);
        var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(320, placeholder.PixelWidth);
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);
        // 文本卡永远不排队。
        var text = new BarCard { Id = 77, Kind = EntryKind.Text, Text = "word" };
        harness.Bar.RequestSharpImage(text);
        Assert.False(text.SharpRequested);
        Assert.Null(text.Thumbnail);
    });

    [Fact]
    public Task A_released_card_never_receives_the_in_flight_decode_that_was_already_queued() => ui.Run(() =>
    {
        using var harness = OpenBar(1600, 1200);
        var card = ImageCard(harness.Store, harness.Original, 1600, 1200);

        // 请求后立刻模拟容器回收（解码多半还在后台排队或在途）。
        harness.Bar.RequestSharpImage(card);
        card.ReleaseSharp();
        PumpFor(400);

        Assert.Null(card.Thumbnail);
        Assert.False(card.IsSharp);
        Assert.False(card.SharpRequested);
    });

    [Fact]
    public Task A_failed_sharp_decode_restores_the_stored_thumbnail_instead_of_a_blank_card() => ui.Run(() =>
    {
        using var harness = OpenBar(800, 500);
        var card = ImageCard(harness.Store, harness.Original, 800, 500);
        // 原图在离屏期间被保留期清掉：文件没了，HasOriginal 仍是建卡时的快照。
        File.Delete(harness.Original);

        harness.Bar.RequestSharpImage(card);
        Assert.True(PumpUntil(() => card.Thumbnail is not null), "stored thumbnail fallback did not land");
        Assert.False(card.IsSharp);
        var fallback = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
        Assert.Equal(320, fallback.PixelWidth);
        Assert.True(card.SharpRequested);
    });
}
