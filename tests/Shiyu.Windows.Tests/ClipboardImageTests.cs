using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

// The clipboard image's render pipeline, driven directly through the internal
// constructor so no real clipboard is opened. These cover the two paths that
// differ: a PNG source keeps its original bytes for FullPng, while a DIB
// source is wrapped and encoded; and BuildDib is the paste-back inverse.
public sealed class ClipboardImageTests
{
    private const int Width = 320;
    private const int Height = 120;

    /// <summary>A bitmap with a different pixel in every position, so a row-order or offset mistake cannot hide.</summary>
    private static BitmapSource Source(int width = Width, int height = Height, bool opaque = false)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                pixels[i] = (byte)(x * 7 + y * 3);
                pixels[i + 1] = (byte)(x * 2 + y * 11);
                pixels[i + 2] = (byte)(x * 5 + y * 13 + 40);
                pixels[i + 3] = opaque ? (byte)255 : (byte)(200 + (x + y) % 56);
            }
        }

        var bitmap = BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Png(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] Bgra(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        var stride = converted.PixelWidth * 4;
        var bytes = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    private static BitmapSource Decode(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    [Fact]
    public async Task A_png_source_keeps_its_original_bytes_for_the_full_image()
    {
        var png = Png(Source());
        var image = new WindowsClipboardImage(png, isPng: true);

        var rendered = await image.RenderAsync();

        // The clipboard's PNG is stored untouched, not re-encoded.
        Assert.Same(png, rendered.FullPng);
        Assert.Equal((Width, Height), PngSize.Read(rendered.FullPng));
        Assert.Equal(Width, rendered.Width);
        Assert.Equal(Height, rendered.Height);

        // Decoding the stored form yields the same pixels the clipboard published.
        var decoded = Decode(rendered.FullPng);
        Assert.Equal(Bgra(Source()), Bgra(decoded));
    }

    [Fact]
    public async Task A_png_source_still_produces_a_shrunk_thumbnail_and_a_fingerprint()
    {
        var image = new WindowsClipboardImage(Png(Source()), isPng: true);

        var first = await image.RenderAsync();
        var second = await image.RenderAsync();

        var thumbnail = Decode(first.ThumbnailPng);
        Assert.Equal(240, thumbnail.PixelWidth);
        Assert.Equal(90, thumbnail.PixelHeight);
        Assert.Equal((240, 90), PngSize.Read(first.ThumbnailPng));

        // The fingerprint is a property of the decoded pixels, not of the bytes;
        // a second render of the same bytes must produce the same one.
        Assert.NotEqual(0, first.Fingerprint);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public async Task A_dib_source_is_still_wrapped_and_encoded_as_a_png()
    {
        // A legacy CF_DIB is BI_RGB without an alpha channel, so the decoded
        // bitmap is opaque; the encoded PNG is still exactly those pixels.
        var source = Source(opaque: true);
        var dib = WindowsClipboardImage.BuildDib(source);
        var image = new WindowsClipboardImage(dib, isPng: false);

        var rendered = await image.RenderAsync();

        // Not the raw DIB: a real PNG of the same pixels and size.
        Assert.NotEqual(dib, rendered.FullPng);
        Assert.Equal((Width, Height), PngSize.Read(rendered.FullPng));
        Assert.Equal(Bgra(source), Bgra(Decode(rendered.FullPng)));
        Assert.Equal(Width, rendered.Width);
        Assert.Equal(Height, rendered.Height);
        Assert.NotEqual(0, rendered.Fingerprint);
    }

    [Fact]
    public async Task Preparing_a_png_source_matches_rendering_without_encoding_until_asked()
    {
        var png = Png(Source());
        var image = new WindowsClipboardImage(png, isPng: true);
        var rendered = await image.RenderAsync();

        // Prepare and encode run on one background thread, as the pipeline
        // awaits them on its serial task chain: WPF's decoded frame keeps the
        // affinity of the thread that decoded it.
        var (fingerprint, encoded) = await Task.Run(async () =>
        {
            var prepared = await image.PrepareAsync();
            return (prepared.Fingerprint, await prepared.EncodeAsync());
        });

        Assert.Equal(rendered.Fingerprint, fingerprint);
        Assert.Same(png, encoded.FullPng);
        Assert.Equal(rendered.ThumbnailPng, encoded.ThumbnailPng);
        Assert.Equal(rendered.Width, encoded.Width);
        Assert.Equal(rendered.Height, encoded.Height);
        Assert.Equal(rendered.Fingerprint, encoded.Fingerprint);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 3)]
    [InlineData(4, 4)]
    [InlineData(7, 1)]
    [InlineData(13, 7)]
    [InlineData(2, 5)]
    [InlineData(1, 9)]
    public void BuildDib_matches_the_previous_two_buffer_layout_byte_for_byte(int width, int height)
    {
        var bitmap = Source(width, height);

        var actual = WindowsClipboardImage.BuildDib(bitmap);
        var expected = ReferenceBuildDib(bitmap);

        Assert.Equal(expected.Length, actual.Length);
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"DIB mismatch for {width}x{height}");

        // Header: BITMAPINFOHEADER, top-down positive height, 32-bit BI_RGB.
        Assert.Equal(40, BitConverter.ToInt32(actual, 0));
        Assert.Equal(width, BitConverter.ToInt32(actual, 4));
        Assert.Equal(height, BitConverter.ToInt32(actual, 8));
        Assert.Equal(1, BitConverter.ToInt16(actual, 12));
        Assert.Equal(32, BitConverter.ToInt16(actual, 14));
        Assert.Equal(0, BitConverter.ToInt32(actual, 16));
        Assert.Equal(width * 4 * height, BitConverter.ToInt32(actual, 20));
    }

    [Fact]
    public void BuildDib_writes_rows_bottom_up()
    {
        var bitmap = Source(3, 3);
        var pixels = Bgra(bitmap);
        var dib = WindowsClipboardImage.BuildDib(bitmap);

        // DIB row 0 is the bitmap's last row, and its first pixel is B,G,R,A.
        var lastRowStart = 2 * 3 * 4;
        Assert.Equal(pixels[lastRowStart..(lastRowStart + 4)], dib[40..44]);
        Assert.Equal(pixels[0..4], dib[(40 + 2 * 12)..(40 + 2 * 12 + 4)]);
    }

    [Fact]
    public void A_png_whose_ihdr_disagrees_with_the_decoded_size_falls_back_to_re_encoding()
    {
        var png = Png(Source());
        var bitmap = Decode(png);

        // Same bytes, but the bitmap reports a different width: the stored
        // full image must be re-encoded at the bitmap's real size, not passed
        // through as a PNG that claims the wrong dimensions.
        var reencoded = WindowsClipboardImage.FullPng(bitmap, LyingIhdr(png, width: 999, height: 999), isPng: true);
        Assert.NotSame(png, reencoded);
        Assert.Equal((Width, Height), PngSize.Read(reencoded));
        Assert.Equal(Bgra(Source()), Bgra(Decode(reencoded)));
    }

    [Fact]
    public void Bytes_that_are_not_a_png_are_never_passed_through_as_the_full_image()
    {
        var bitmap = Decode(Png(Source()));
        var notPng = new byte[32];

        var encoded = WindowsClipboardImage.FullPng(bitmap, notPng, isPng: true);

        Assert.NotSame(notPng, encoded);
        Assert.Equal((Width, Height), PngSize.Read(encoded));
    }

    [Fact]
    public async Task A_png_with_alpha_keeps_its_bytes_and_still_produces_a_decodable_thumbnail()
    {
        // The source has partial alpha everywhere: the original bytes must be
        // preserved and the thumbnail must still be a valid PNG of a known size.
        var png = Png(Source(opaque: false));
        var image = new WindowsClipboardImage(png, isPng: true);

        var rendered = await image.RenderAsync();

        Assert.Same(png, rendered.FullPng);
        Assert.Equal((240, 90), PngSize.Read(rendered.ThumbnailPng));
        Assert.Equal(Bgra(Source(opaque: false)), Bgra(Decode(rendered.FullPng)));
        Assert.NotEqual(0, rendered.Fingerprint);
    }

    /// <summary>Rewrites only the IHDR width/height fields, keeping the rest of a valid PNG intact.</summary>
    private static byte[] LyingIhdr(byte[] png, int width, int height)
    {
        var copy = (byte[])png.Clone();
        copy[16] = (byte)(width >> 24);
        copy[17] = (byte)(width >> 16);
        copy[18] = (byte)(width >> 8);
        copy[19] = (byte)width;
        copy[20] = (byte)(height >> 24);
        copy[21] = (byte)(height >> 16);
        copy[22] = (byte)(height >> 8);
        copy[23] = (byte)height;
        return copy;
    }

    /// <summary>The original implementation, kept here as the reference: two buffers, counted copy, row flip.</summary>
    private static byte[] ReferenceBuildDib(BitmapSource bitmap)
    {
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        var dib = new byte[40 + pixels.Length];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(width).CopyTo(dib, 4);
        BitConverter.GetBytes(height).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);
        BitConverter.GetBytes(pixels.Length).CopyTo(dib, 20);

        for (var y = 0; y < height; y++)
        {
            Buffer.BlockCopy(pixels, (height - 1 - y) * stride, dib, 40 + y * stride, stride);
        }

        return dib;
    }
}
