using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// 10WH 懒解码：窄条整页绑定时不再读整页缩略图 blob、不再解码 240px 缩略图；只有卡片上屏
/// （RequestSharpImage）或打开预览时才从数据库按 id 取字节解占位，离屏回收时位图与压缩字节
/// 一并释放，滚回视口再从数据库恢复。这里用真实 EntryStore/BarWindow（不开窗口）验证
/// BindPage/CardFor/EnsureThumbnail/ReleaseSharp 的状态机。
/// </summary>
[Collection(nameof(StaHost))]
public sealed class BarLazyThumbnailTests(StaHost ui)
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

    private static string WriteOriginal(int width, int height)
    {
        var directory = Path.Combine(Path.GetTempPath(), "shiyu-bar-lazy-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "original.png");
        File.WriteAllBytes(path, Png(width, height));
        return path;
    }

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

    private static T Field<T>(BarWindow bar, string name)
        => (T)typeof(BarWindow)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(bar)!;

    private static void Rebuild(BarWindow bar)
        => typeof(BarWindow)
            .GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(bar, [false]);

    private sealed record BarHarness(BarWindow Bar, EntryStore Store, string? TempDirectory) : IDisposable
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

    private static BarHarness OpenUnshownBar()
    {
        var io = new NoInput();
        var store = EntryStore.Open(":memory:");
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io), new(), new FileTypeIcons());
        return new BarHarness(bar, store, null);
    }

    [Fact]
    public void ThumbnailIds_reports_only_ids_with_a_non_empty_stored_thumbnail()
    {
        using var store = EntryStore.Open(":memory:");
        var now = DateTimeOffset.UtcNow;
        var withThumb = store.AppendImage("t", Png(8, 8), "C:/x.png", "test", now);
        var emptyThumb = store.AppendImage("e", [], "C:/y.png", "test", now.AddSeconds(1));
        var text = store.Append("hello", "test", now.AddSeconds(2), html: "<b>hello</b>");

        Assert.Empty(store.ThumbnailIds([]));
        var found = store.ThumbnailIds([withThumb.Id, emptyThumb.Id, text.Id, 999_999]);
        Assert.Equal([withThumb.Id], found.Order().ToArray());
        // 不存在的 id、文本条目、空缩略图都不算；非图片条目带缩略图也会照实报出（调用方按 kind 过滤）。
        Assert.DoesNotContain(emptyThumb.Id, found);
        Assert.DoesNotContain(text.Id, found);
    }

    [Fact]
    public Task Binding_a_page_leaves_every_image_thumbnail_unread_and_undecoded_until_the_card_comes_on_screen() => ui.Run(() =>
    {
        using var harness = OpenUnshownBar();
        var now = DateTimeOffset.UtcNow;
        var originals = new List<string>();
        try
        {
            var imageIds = new List<long>();
            for (var i = 0; i < 40; i++)
            {
                var original = WriteOriginal(800, 500);
                originals.Add(original);
                var entry = harness.Store.AppendImage(
                    $"图片 {i}", Png(320, 200), original, "probe-paint", now.AddMinutes(-i), 800, 500);
                imageIds.Add(entry.Id);
            }

            harness.Store.Append("plain text", "probe-notepad", now.AddMinutes(-100));
            var browser = Field<HistoryBrowser>(harness.Bar, "_browser");
            browser.Reset();
            Rebuild(harness.Bar);

            var cards = Field<ObservableCollection<BarCard>>(harness.Bar, "_cards");
            var images = cards.Where(card => card.Kind == EntryKind.Image).ToList();
            Assert.Equal(40, images.Count);
            // 整页绑定后：没有一张图片卡解了缩略图，也没有一张读过 blob 字节。
            Assert.All(images, card =>
            {
                Assert.Null(card.Thumbnail);
                Assert.Null(card.StoredThumbnailPng);
                Assert.True(card.HasStoredThumbnail);
                Assert.False(card.IsSharp);
                Assert.False(card.SharpRequested);
            });
            var pending = typeof(BarWindow)
                .GetField("_pendingBackfills", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(harness.Bar)!;
            Assert.Equal(0, (int)pending.GetType().GetProperty("Count")!.GetValue(pending)!);

            // 只让 6 张卡「上屏」（容器 realized 会走 PrepareTray → RequestSharpImage）。
            var realized = images.Take(6).ToList();
            foreach (var card in realized)
            {
                harness.Bar.RequestSharpImage(card);
                var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
                Assert.Equal(320, placeholder.PixelWidth);
                Assert.False(card.IsSharp);
            }

            Assert.True(PumpUntil(() => realized.All(card => card.IsSharp)), "sharp decodes did not land");
            Assert.All(realized, card => Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail));

            // 其余 34 张仍然没有任何位图，也没有被读过字节。
            Assert.All(images.Skip(6), card =>
            {
                Assert.Null(card.Thumbnail);
                Assert.Null(card.StoredThumbnailPng);
                Assert.False(card.IsSharp);
                Assert.False(card.SharpRequested);
            });
        }
        finally
        {
            foreach (var original in originals)
            {
                try { Directory.Delete(Path.GetDirectoryName(original)!, recursive: true); } catch (IOException) { /* expected: best-effort temp cleanup */ }
            }
        }
    });

    [Fact]
    public Task Requesting_a_sharp_image_lazily_decodes_the_stored_placeholder_even_without_an_original() => ui.Run(() =>
    {
        using var harness = OpenUnshownBar();
        var original = WriteOriginal(800, 500);
        try
        {
            var entry = harness.Store.AppendImage(
                "图片", Png(320, 200), original, "probe-paint", DateTimeOffset.UtcNow, 800, 500);
            // 与 BindPage 建出的卡一致：有存储缩略图的事实已知，但字节与位图都还没读。
            var card = new BarCard
            {
                Id = entry.Id,
                Kind = EntryKind.Image,
                Text = entry.Text,
                ImageHeight = 120,
                PixelWidth = 800,
                PixelHeight = 500,
                OriginalPath = original,
                HasOriginal = false,
                HasStoredThumbnail = true,
            };

            harness.Bar.RequestSharpImage(card);

            // 原图不在：不排队 sharp，但 240px 占位已从数据库同步补上（不是占位色块）。
            Assert.False(card.SharpRequested);
            Assert.False(card.IsSharp);
            var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
            Assert.Equal(320, placeholder.PixelWidth);
            Assert.NotNull(card.StoredThumbnailPng);
            Assert.True(PumpUntil(() => card.Thumbnail is not null));
            Assert.False(card.IsSharp);

            // 文本卡与没有存储缩略图的卡不会凭空长出占位。
            var text = new BarCard { Id = 77, Kind = EntryKind.Text, Text = "word" };
            harness.Bar.RequestSharpImage(text);
            Assert.Null(text.Thumbnail);
            var noThumb = new BarCard
            {
                Id = 123_456, Kind = EntryKind.Image, Text = "图片", ImageHeight = 120, HasStoredThumbnail = false,
            };
            Assert.Null(harness.Bar.EnsureThumbnail(noThumb));
            Assert.Null(noThumb.Thumbnail);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(original)!, recursive: true); } catch (IOException) { /* expected: best-effort temp cleanup */ }
        }
    });

    [Fact]
    public Task Recycling_a_card_releases_the_thumbnail_bitmap_and_bytes_and_returning_restores_them_from_the_store() => ui.Run(() =>
    {
        using var harness = OpenUnshownBar();
        var original = WriteOriginal(800, 500);
        try
        {
            var entry = harness.Store.AppendImage(
                "图片", Png(320, 200), original, "probe-paint", DateTimeOffset.UtcNow, 800, 500);
            var card = new BarCard
            {
                Id = entry.Id,
                Kind = EntryKind.Image,
                Text = entry.Text,
                ImageHeight = 120,
                PixelWidth = 800,
                PixelHeight = 500,
                OriginalPath = original,
                HasOriginal = true,
                HasStoredThumbnail = true,
            };

            harness.Bar.RequestSharpImage(card);
            Assert.True(PumpUntil(() => card.IsSharp), "sharp decode did not land");
            // LandSharp 落地后不再需要压缩字节缓存。
            Assert.Null(card.StoredThumbnailPng);

            // 滚出视口：容器回收释放 sharp 位图与（若有）字节缓存，但「数据库存着缩略图」仍为真。
            card.ReleaseSharp();
            Assert.Null(card.Thumbnail);
            Assert.Null(card.StoredThumbnailPng);
            Assert.False(card.IsSharp);
            Assert.False(card.SharpRequested);
            Assert.True(card.HasStoredThumbnail);
            Assert.True(card.NeedsThumbnailPlaceholder);

            // 滚回视口：PrepareTray → RequestSharpImage 从数据库按 id 重新取字节，同步 240px 占位，再重解 sharp。
            harness.Bar.RequestSharpImage(card);
            var placeholder = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);
            Assert.Equal(320, placeholder.PixelWidth);
            Assert.False(card.IsSharp);
            Assert.True(card.SharpRequested);
            Assert.True(PumpUntil(() => card.IsSharp), "re-requested sharp decode did not land");
            Assert.Null(card.StoredThumbnailPng);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(original)!, recursive: true); } catch (IOException) { /* expected: best-effort temp cleanup */ }
        }
    });

    [Fact]
    public Task A_card_whose_stored_thumbnail_is_empty_has_no_placeholder_and_keeps_its_sharp_bitmap() => ui.Run(() =>
    {
        using var harness = OpenUnshownBar();
        var now = DateTimeOffset.UtcNow;
        var original = WriteOriginal(800, 500);
        try
        {
            var entry = harness.Store.AppendImage("empty thumb", [], original, "probe-paint", now, 800, 500);
            var browser = Field<HistoryBrowser>(harness.Bar, "_browser");
            browser.Reset();
            Rebuild(harness.Bar);
            var card = Assert.Single(Field<ObservableCollection<BarCard>>(harness.Bar, "_cards"),
                row => row.Kind == EntryKind.Image);
            Assert.False(card.HasStoredThumbnail);

            harness.Bar.RequestSharpImage(card);
            Assert.True(PumpUntil(() => card.IsSharp), "sharp decode did not land");
            var sharp = Assert.IsAssignableFrom<BitmapSource>(card.Thumbnail);

            // 没有存储缩略图可退回：回收保留 sharp 位图（#14 旧行为），不让卡片再上屏空着。
            card.ReleaseSharp();
            Assert.True(card.IsSharp);
            Assert.Same(sharp, card.Thumbnail);
            Assert.True(card.SharpRequested);
            Assert.False(card.NeedsThumbnailPlaceholder);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(original)!, recursive: true); } catch (IOException) { /* expected: best-effort temp cleanup */ }
        }
    });
}
