using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;

namespace Shiyu.App.Tests;

// The library row's thumbnail is decoded at the row box's on-screen width
// (64 DIP x display scale), not a fixed 240 px. 150% -> 96 px, 200% -> 128 px;
// a fixed 240 was 6.25x the displayed pixels at 150% and stayed in memory for
// every loaded row. See docs/10wh/library-thumb-size.md.
[Collection(nameof(StaHost))]
public sealed class LibraryThumbnailWidthTests(StaHost ui)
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

    private static Entry ImageEntry() => new(1, "图片", "fixture", DateTimeOffset.UtcNow)
    {
        Kind = EntryKind.Image,
        ImageWidth = 320,
        ImageHeight = 200,
    };

    [Theory]
    [InlineData(1.0, 64)]
    [InlineData(1.1, 71)]
    [InlineData(1.25, 80)]
    [InlineData(1.5, 96)]
    [InlineData(1.75, 112)]
    [InlineData(2.0, 128)]
    [InlineData(2.5, 160)]
    public void Row_box_width_scales_with_display_dpi_and_rounds_up(double scale, int expected) =>
        Assert.Equal(expected, LibraryWindow.ThumbnailPixelWidth(scale));

    [Fact]
    public void A_degenerate_scale_still_asks_for_at_least_one_pixel()
    {
        Assert.Equal(1, LibraryWindow.ThumbnailPixelWidth(0));
        Assert.Equal(1, LibraryWindow.ThumbnailPixelWidth(-1));
    }

    [Theory]
    [InlineData(96)]
    [InlineData(128)]
    [InlineData(64)]
    public Task EntryItem_decodes_the_thumbnail_at_the_requested_width_and_keeps_image_row_semantics(int width) => ui.Run(() =>
    {
        var png = Png(320, 200);
        var entry = ImageEntry();
        var payload = new EntryBlobs(entry.Id, png, null, null);

        var item = EntryItem.From(entry, payload, _ => null, showIcon: false, query: null, thumbnailWidth: width);

        var thumbnail = Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail);
        Assert.Equal(width, thumbnail.PixelWidth);
        Assert.Equal(width * 200 / 320, thumbnail.PixelHeight);
        Assert.True(thumbnail.IsFrozen);

        // What the row depends on: LibraryList.cs:123 row height (72 for image
        // rows with a thumbnail), ThumbnailVisibility, CopySelection:875,
        // LibraryDetail:92,569 and the library probes all test Thumbnail is not
        // null — the scaled decode must keep that true.
        Assert.Equal(Visibility.Visible, item.ThumbnailVisibility);
        Assert.True(DesignTokens.ListRowHeightImage > DesignTokens.ListRowHeight);
        Assert.True(item is { Kind: EntryKind.Image, Thumbnail: not null });
    });

    [Fact]
    public Task EntryItem_without_a_payload_keeps_the_text_row_height_and_hidden_thumbnail() => ui.Run(() =>
    {
        var entry = ImageEntry();
        var item = EntryItem.From(entry, null, _ => null, showIcon: false, query: null, thumbnailWidth: 96);

        Assert.Null(item.Thumbnail);
        Assert.Equal(Visibility.Collapsed, item.ThumbnailVisibility);
        Assert.False(item is { Kind: EntryKind.Image, Thumbnail: not null });
    });

    [Fact]
    public Task The_default_width_stays_240_for_other_callers_and_probes() => ui.Run(() =>
    {
        var png = Png(320, 200);
        var entry = ImageEntry();
        var payload = new EntryBlobs(entry.Id, png, null, null);

        var item = EntryItem.From(entry, payload, _ => null, showIcon: false, query: null);
        var thumbnail = Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail);
        Assert.Equal(240, thumbnail.PixelWidth);
        Assert.Equal(240, EntryItem.DefaultThumbnailWidth);
    });

    [Theory]
    [InlineData(96)]
    [InlineData(128)]
    [InlineData(240)]
    public Task AppIconCache_decodes_at_the_requested_width_without_changing_its_contract(int width) => ui.Run(() =>
    {
        var png = Png(320, 200);
        var decoded = Assert.IsAssignableFrom<BitmapImage>(AppIconCache.Decode(png, width));
        Assert.Equal(width, decoded.PixelWidth);
        Assert.True(decoded.IsFrozen);
        Assert.Null(AppIconCache.Decode(null, width));
        Assert.Null(AppIconCache.Decode([], width));
    });

    [Fact]
    public Task Appending_a_page_uses_the_windows_thumbnail_width_and_a_dpi_change_rebuilds() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var now = DateTimeOffset.UtcNow;
        var png = Png(320, 200);
        for (var i = 0; i < 3; i++)
        {
            store.AppendImage($"图片 {i}", png, $"C:\\fixture\\{i}.png", "fixture", now.AddMinutes(-i), 320, 200);
        }

        var window = new LibraryWindow(store, null!, new ImageArchive(Path.Combine(Path.GetTempPath(), "shiyu-unused")),
            _ => throw new NotSupportedException(), new AppIconCache(store));
        try
        {
            // Row boxes are 64 DIP wide: the decoded bitmap follows the window's
            // screen DPI, and a DPI change on another monitor re-decodes at the
            // new width without losing the image-row semantics.
            var width = window.ThumbnailWidth;
            Assert.Contains(width, new[] { 64, 80, 96, 112, 128, 160 });
            Assert.Equal(3, window.EntryList.Items.Count);
            Assert.All(window.EntryList.Items.Cast<EntryItem>(), item =>
            {
                var bitmap = Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail);
                Assert.Equal(width, bitmap.PixelWidth);
                Assert.Equal(Visibility.Visible, item.ThumbnailVisibility);
            });

            window.UpdateThumbnailWidth(2.0);
            Assert.Equal(128, window.ThumbnailWidth);
            Assert.Equal(3, window.EntryList.Items.Count);
            Assert.All(window.EntryList.Items.Cast<EntryItem>(), item => Assert.Equal(128, Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail).PixelWidth));

            window.UpdateThumbnailWidth(1.5);
            Assert.Equal(96, window.ThumbnailWidth);
            Assert.All(window.EntryList.Items.Cast<EntryItem>(), item => Assert.Equal(96, Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail).PixelWidth));

            // Same scale again: no rebuild, same item instances.
            var first = window.EntryList.Items.Cast<EntryItem>().First();
            window.UpdateThumbnailWidth(1.5);
            Assert.Same(first, window.EntryList.Items.Cast<EntryItem>().First());

            // A DPI change after scrolling to the second page re-reads the
            // first page at the new width (same as Reload).
            window.UpdateThumbnailWidth(1.0);
            Assert.Equal(64, window.ThumbnailWidth);
            Assert.All(window.EntryList.Items.Cast<EntryItem>(), item => Assert.Equal(64, Assert.IsAssignableFrom<BitmapImage>(item.Thumbnail).PixelWidth));
        }
        finally
        {
            window.Close();
        }
    });
}
