using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

[Collection(nameof(StaHost))]
public sealed class PreviewOriginalsTests(StaHost ui)
{
    private static BitmapSource Image()
    {
        var pixels = new byte[8 * 8 * 4];
        var bitmap = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, pixels, 8 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    [Fact]
    public Task Releasing_originals_empties_the_cache_and_clears_a_hidden_source() => ui.Run(() =>
    {
        var preview = new PreviewWindow(new FileTypeIcons(), new FileExistenceCache()) { TryReservePin = () => true };
        try
        {
            for (var i = 0; i < 6; i++)
            {
                preview.KeepOriginal(@$"C:\fixture\{i}.png", (64, 64), Image());
            }

            // The cache keeps at most four, newest first.
            Assert.Equal(4, preview.OriginalsCount);

            preview.ReleaseOriginals();

            Assert.Equal(0, preview.OriginalsCount);
            Assert.False(preview.HasImageSource);
        }
        finally
        {
            preview.Close();
        }
    });

    [Fact]
    public Task TakeDown_alone_keeps_the_originals_for_the_warm_revisit() => ui.Run(() =>
    {
        var preview = new PreviewWindow(new FileTypeIcons(), new FileExistenceCache()) { TryReservePin = () => true };
        try
        {
            preview.KeepOriginal(@"C:\fixture\a.png", (64, 64), Image());
            preview.KeepOriginal(@"C:\fixture\b.png", (64, 64), Image());

            // Not shown: TakeDown is a no-op, and must not be the path that
            // clears the warm cache (probe-preview-decode-cost relies on it).
            preview.TakeDown();

            Assert.Equal(2, preview.OriginalsCount);
        }
        finally
        {
            preview.Close();
        }
    });

    [Fact]
    public Task Closing_the_panel_releases_the_originals() => ui.Run(() =>
    {
        var preview = new PreviewWindow(new FileTypeIcons(), new FileExistenceCache()) { TryReservePin = () => true };
        preview.KeepOriginal(@"C:\fixture\a.png", (64, 64), Image());
        preview.KeepOriginal(@"C:\fixture\b.png", (64, 64), Image());
        Assert.Equal(2, preview.OriginalsCount);

        preview.Close();

        Assert.Equal(0, preview.OriginalsCount);
    });
}

