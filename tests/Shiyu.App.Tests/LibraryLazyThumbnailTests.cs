using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App.Tests;

// 10WH: a library row holds only the compressed thumbnail PNG; the bitmap is
// decoded on first access (row template binding / probe / detail), cached on
// the row, and released when the virtualized container is recycled. Loading a
// 100-row page must not decode 100 thumbnails, and scrolling must not keep
// every row's decoded pixels alive. See docs/10wh/lazy-library-thumbs.md.
[Collection(nameof(StaHost))]
public sealed class LibraryLazyThumbnailTests(StaHost ui)
{
    private static byte[] Png(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x80;
            pixels[i + 1] = 0x60;
            pixels[i + 2] = 0x40;
            pixels[i + 3] = 0xFF;
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static Entry ImageEntry(long id = 1) => new(id, "图片", "fixture", DateTimeOffset.UtcNow)
    {
        Kind = EntryKind.Image,
        ImageWidth = 320,
        ImageHeight = 200,
    };

    private static EntryBlobs Payload(Entry entry, byte[] png) => new(entry.Id, png, null, null);

    private static EntryItem Item(Entry entry, byte[] png, int width = 96)
        => EntryItem.From(entry, Payload(entry, png), _ => null, showIcon: false, query: null, thumbnailWidth: width);

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public Task From_keeps_the_compressed_png_and_only_decodes_on_first_access() => ui.Run(() =>
    {
        var png = Png(320, 200);
        var entry = ImageEntry();
        var item = EntryItem.From(entry, Payload(entry, png), _ => null, showIcon: false, query: null, thumbnailWidth: 96);

        // Building the row stores the compressed bytes and the decode width; it
        // does not allocate a bitmap for a row the list may never display.
        Assert.Same(png, item.ThumbnailPng);
        Assert.Equal(96, item.ThumbnailWidth);
        Assert.True(item.HasThumbnail);
        Assert.False(item.IsThumbnailDecoded);
        Assert.Null(item.CachedThumbnail);

        // First access (what the row template binding does) decodes at the DPI
        // width and freezes the bitmap; the second access returns the same one.
        var first = Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail);
        Assert.Equal(96, first.PixelWidth);
        Assert.Equal(60, first.PixelHeight);
        Assert.True(first.IsFrozen);
        Assert.True(item.IsThumbnailDecoded);
        Assert.Same(first, item.Thumbnail);
        Assert.Same(first, item.CachedThumbnail);
        Assert.Equal(Visibility.Visible, item.ThumbnailVisibility);
        Assert.Same(first, item.Thumbnail);

        // Container recycling releases the bitmap but keeps the compressed bytes
        // and the row semantics; the next access (scrolling back) decodes again.
        item.ReleaseThumbnail();
        Assert.False(item.IsThumbnailDecoded);
        Assert.Null(item.CachedThumbnail);
        Assert.Same(png, item.ThumbnailPng);
        Assert.True(item.HasThumbnail);

        var second = Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail);
        Assert.Equal(96, second.PixelWidth);
        Assert.True(second.IsFrozen);
        Assert.NotSame(first, second);
        Assert.Same(second, item.Thumbnail);
    });

    [Fact]
    public Task A_row_without_payload_or_with_empty_png_has_no_thumbnail_and_never_decodes() => ui.Run(() =>
    {
        var entry = ImageEntry();
        foreach (var payload in new EntryBlobs?[] { null, new EntryBlobs(entry.Id, null, null, null), Payload(entry, []) })
        {
            var item = EntryItem.From(entry, payload, _ => null, showIcon: false, query: null, thumbnailWidth: 96);

            Assert.False(item.HasThumbnail);
            Assert.False(item.IsThumbnailDecoded);
            Assert.Null(item.Thumbnail);
            Assert.Null(item.CachedThumbnail);
            Assert.Equal(Visibility.Collapsed, item.ThumbnailVisibility);
        }
    });

    [Fact]
    public Task A_corrupt_png_stays_hidden_without_throwing() => ui.Run(() =>
    {
        var entry = ImageEntry();
        var item = EntryItem.From(entry, Payload(entry, [1, 2, 3, 4]), _ => null, showIcon: false, query: null, thumbnailWidth: 96);

        // The old eager path collapsed a row whose PNG would not decode; the
        // lazy property keeps that (ThumbnailVisibility asks Thumbnail, and a
        // failed decode is cached as null rather than retried per binding).
        Assert.True(item.HasThumbnail);
        Assert.Null(item.Thumbnail);
        Assert.Equal(Visibility.Collapsed, item.ThumbnailVisibility);
        Assert.True(item.IsThumbnailDecoded);
        Assert.Null(item.Thumbnail);
    });

    [Fact]
    public Task Decoding_and_releasing_a_thumbnail_does_not_change_row_equality() => ui.Run(() =>
    {
        var png = Png(320, 200);
        var entry = ImageEntry();
        var a = Item(entry, png);
        var baseline = new HashSet<EntryItem> { a };
        var hash = a.GetHashCode();

        // Two rows built independently keep the eager-record semantics: each
        // owns its own bitmap (before: two BitmapImage instances; now: two
        // cache slots) so they are not equal even with identical data, and a
        // `with` clone shares the row's cached bitmap (same slot reference).
        var b = Item(entry, png);
        Assert.NotEqual(a, b);
        var clone = a with { };
        Assert.Equal(a, clone);
        Assert.Equal(hash, clone.GetHashCode());
        Assert.True(baseline.Contains(a));

        // Decoding and recycling change neither Equals nor the hash code — WPF
        // finds containers/selected items by Equals, set membership must not
        // flip when a row is realized or scrolled out of view.
        _ = a.Thumbnail;
        Assert.True(a.Equals(a));
        Assert.Equal(hash, a.GetHashCode());
        Assert.True(baseline.Contains(a));
        Assert.Equal(a, clone);

        a.ReleaseThumbnail();
        Assert.True(a.Equals(a));
        Assert.Equal(hash, a.GetHashCode());
        Assert.True(baseline.Contains(a));
        Assert.Equal(a, clone);

        // Different decode widths stay distinct (the DPI width is part of the row).
        Assert.NotEqual(a, Item(entry, png, width: 128));
    });

    [Fact]
    public Task Building_a_hundred_image_rows_does_not_decode_any_thumbnail() => ui.Run(() =>
    {
        var png = Png(320, 200);
        var entries = Enumerable.Range(1, 100).Select(id => ImageEntry(id)).ToList();
        var payloads = entries.ToDictionary(entry => entry.Id, entry => Payload(entry, png));

        // Warm the JIT paths so the comparison is not measuring first-call overhead.
        _ = EntryItem.From(entries[0], payloads[entries[0].Id], _ => null, showIcon: false, query: null, thumbnailWidth: 96);
        _ = AppIconCache.Decode(png, 96);

        var fromClock = Stopwatch.StartNew();
        var items = entries
            .Select(entry => EntryItem.From(entry, payloads[entry.Id], _ => null, showIcon: false, query: null, thumbnailWidth: 96))
            .ToList();
        fromClock.Stop();

        Assert.Equal(100, items.Count);
        Assert.All(items, item =>
        {
            Assert.True(item.HasThumbnail);
            Assert.False(item.IsThumbnailDecoded);
            Assert.Null(item.CachedThumbnail);
        });

        var decodeClock = Stopwatch.StartNew();
        var decoded = new List<ImageSource?>();
        for (var i = 0; i < 100; i++)
        {
            decoded.Add(AppIconCache.Decode(png, 96));
        }

        decodeClock.Stop();
        Assert.All(decoded, bitmap => Assert.NotNull(bitmap));

        // Building the page is just model construction; decoding 100 thumbnails
        // is what the old eager From did. The gap should be several times even
        // on a loaded CI machine (measured ~0.02 ms vs ~0.3 ms per row).
        Assert.True(fromClock.Elapsed < decodeClock.Elapsed / 2,
            $"From(100 rows)={fromClock.Elapsed.TotalMilliseconds:F2} ms vs Decode(100)={decodeClock.Elapsed.TotalMilliseconds:F2} ms");
    });

    [Fact]
    public Task A_real_window_appends_a_hundred_rows_without_decoding_unshown_rows() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var now = DateTimeOffset.UtcNow;
        var png = Png(320, 200);
        for (var i = 0; i < 100; i++)
        {
            store.AppendImage($"图片 {i}", png, $"C:\\fixture\\{i}.png", "fixture", now.AddMinutes(-i), 320, 200);
        }

        var window = new LibraryWindow(store, null!, new ImageArchive(Path.Combine(Path.GetTempPath(), "shiyu-unused")),
            _ => throw new NotSupportedException(), new AppIconCache(store));
        try
        {
            var items = window.EntryList.Items.Cast<EntryItem>().ToList();
            Assert.Equal(100, items.Count);
            Assert.All(items, item =>
            {
                Assert.True(item.HasThumbnail);
                Assert.NotNull(item.ThumbnailPng);
                Assert.False(item.IsThumbnailDecoded);
                Assert.Null(item.CachedThumbnail);
            });

            // A DPI change rebuilds the row models at the new width; the new
            // rows still hold only PNG bytes until their templates bind them.
            window.UpdateThumbnailWidth(2.0);
            Assert.All(window.EntryList.Items.Cast<EntryItem>(), item =>
            {
                Assert.Equal(128, item.ThumbnailWidth);
                Assert.False(item.IsThumbnailDecoded);
            });
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Realizing_rows_decodes_only_the_realized_rows_and_recycling_releases_the_rest() => ui.Run(() =>
    {
        var png = Png(320, 200);
        var items = new ObservableCollection<EntryItem>();
        for (var i = 0; i < 100; i++)
        {
            var entry = ImageEntry(i + 1);
            items.Add(Item(entry, png));
        }

        var list = new LibraryList
        {
            Style = (Style)Application.Current.Resources["BareList"],
            SelectionMode = SelectionMode.Single,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);

        // Same bindings the real EntryRowTemplate uses for its thumbnail cell.
        var template = new DataTemplate();
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(FrameworkElement.VisibilityProperty, new Binding(nameof(EntryItem.ThumbnailVisibility)));
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetValue(Image.SourceProperty, new Binding(nameof(EntryItem.Thumbnail)));
        border.AppendChild(image);
        template.VisualTree = border;
        list.ItemTemplate = template;
        list.ItemsSource = items;

        var root = new Grid { Width = 600, Height = 320 };
        root.Children.Add(list);
        root.Measure(new Size(600, 320));
        root.Arrange(new Rect(0, 0, 600, 320));
        root.UpdateLayout();
        Pump();

        var scroller = list.Scroller ?? throw new InvalidOperationException();
        var realized = list.ItemContainerGenerator.Items
            .Cast<EntryItem>()
            .Where(item => list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row && row.ActualHeight > 0)
            .ToList();
        Assert.NotEmpty(realized);
        Assert.True(realized.Count < items.Count, $"realized={realized.Count} of {items.Count}");

        // Only the rows whose templates were applied hold a decoded bitmap; the
        // untouched rows still hold only compressed bytes.
        Assert.All(realized, item => Assert.True(item.IsThumbnailDecoded));
        Assert.All(items.Except(realized), item =>
        {
            Assert.False(item.IsThumbnailDecoded);
            Assert.Null(item.CachedThumbnail);
        });

        // Scroll to the end: old containers are cleared (bitmap released), the
        // new bottom rows are realized and decoded; nothing else accumulates.
        var first = realized[0];
        var firstBitmap = first.CachedThumbnail;
        scroller.ScrollToEnd();
        root.UpdateLayout();
        Pump();

        Assert.False(first.IsThumbnailDecoded);
        Assert.Null(first.CachedThumbnail);
        Assert.Same(png, first.ThumbnailPng);
        Assert.True(first.HasThumbnail);

        var bottom = items.Last();
        Assert.True(bottom.IsThumbnailDecoded);
        Assert.NotNull(bottom.CachedThumbnail);
        var decodedNow = items.Count(item => item.IsThumbnailDecoded);
        Assert.InRange(decodedNow, 1, 24);

        // Scrolling back re-decodes the first row with a fresh bitmap instance.
        scroller.ScrollToTop();
        root.UpdateLayout();
        Pump();
        var again = Assert.IsAssignableFrom<BitmapImage>(first.Thumbnail);
        Assert.NotSame(firstBitmap, again);
        Assert.Equal(96, again.PixelWidth);
        Assert.True(again.IsFrozen);

        root.Children.Clear();
    });
}
