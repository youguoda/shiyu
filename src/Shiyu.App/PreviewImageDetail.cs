using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// Source remains the overview for layout, hit testing and motion. A native
/// crop replaces (never alpha-blends over) that view without a second layout.
/// </summary>
internal sealed class PreviewImage : Image
{
    private BitmapSource? _pixels;
    private Rect _fraction;
    internal PixelRegion? Region { get; private set; }

    internal void Present(BitmapSource pixels, PixelRegion area, int width, int height)
    {
        _pixels = pixels;
        Region = area;
        _fraction = new Rect((double)area.X / width, (double)area.Y / height,
            (double)area.Width / width, (double)area.Height / height);
        InvalidateVisual();
    }

    internal void ClearDetail()
    {
        if (_pixels is null) return;
        _pixels = null;
        Region = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_pixels is null)
        {
            base.OnRender(context);
            return;
        }

        var size = RenderSize;
        context.DrawImage(_pixels, new Rect(_fraction.X * size.Width, _fraction.Y * size.Height,
            _fraction.Width * size.Width, _fraction.Height * size.Height));
    }
}

internal partial class PreviewWindow
{
    // Across all pinned windows allow only one in-flight native crop. WIC
    // decoding itself cannot be interrupted, so superseded work checks again
    // before allocating or publishing a surface.
    private static readonly SemaphoreSlim DetailSlot = new(1, 1);
    private bool _usesRegions;
    private DispatcherTimer? _detailIdle;
    private CancellationTokenSource? _detailRequest;
    private PixelRegion _requestedRegion;

    private void CancelDetail()
    {
        _detailIdle?.Stop();
        var previous = _detailRequest;
        _detailRequest = null;
        previous?.Cancel();
        ImageHost.ClearDetail();
    }

    private PixelRegion? VisibleSource()
    {
        if (!_usesRegions || _square || _takingDown || !IsVisible || _zoom <= _fitZoom * 1.001
            || _shown is not { Kind: EntryKind.Image } card || ImageHost.Source is null
            || ImageHost.Parent is not FrameworkElement viewport) return null;
        var origin = ImageHost.TranslatePoint(default, viewport);
        return PreviewDetail.Visible(card.PixelWidth, card.PixelHeight, origin.X, origin.Y,
            ImageHost.ActualWidth * _imageScaleTransform.ScaleX, ImageHost.ActualHeight * _imageScaleTransform.ScaleY,
            viewport.ActualWidth, viewport.ActualHeight);
    }

    private void RefreshDetail()
    {
        if (!_usesRegions) return;
        var visible = VisibleSource();
        // A second resize/settle callback or a small pan must not send a
        // covered request to the back of the shared decoder queue again.
        if (visible is { } area && (ImageHost.Region?.Contains(area) == true
            || (_detailRequest is not null && _requestedRegion.Contains(area)))) return;
        CancelDetail();
        if (visible is null || _imageDragging || _pendingWheel is not null) return;

        if (_detailIdle is null)
        {
            _detailIdle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
            _detailIdle.Tick += (_, _) =>
            {
                _detailIdle.Stop();
                _ = LoadDetailAsync();
            };
        }
        _detailIdle.Start();
    }

    private async Task LoadDetailAsync()
    {
        if (VisibleSource() is not { } visible || _shown is not { OriginalPath: { Length: > 0 } path } card) return;
        var region = _requestedRegion = PreviewDetail.Expand(visible, card.PixelWidth, card.PixelHeight);
        using var request = _detailRequest = new CancellationTokenSource();
        var token = request.Token;
        try
        {
            await DetailSlot.WaitAsync(token);
            BitmapSource? pixels;
            try
            {
                pixels = await Task.Run(() => DecodeRegion(path, card.PixelWidth, card.PixelHeight, region, token), token);
            }
            finally
            {
                DetailSlot.Release();
            }

            if (pixels is not null && !token.IsCancellationRequested && ReferenceEquals(_shown, card)
                && VisibleSource() is { } current && region.Contains(current))
                ImageHost.Present(pixels, region, card.PixelWidth, card.PixelHeight);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // expected: another pan, zoom, card or close superseded this view.
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
            or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // expected: a missing, damaged or unsupported image keeps its overview.
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.ClipboardImageFailed, failure, ("previewDetail", 1));
        }
        finally
        {
            if (ReferenceEquals(request, _detailRequest)) _detailRequest = null;
        }
    }

    private static BitmapSource? DecodeRegion(string path, int width, int height, PixelRegion area, CancellationToken token)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0) return null;
        var frame = decoder.Frames[0];
        if (frame.PixelWidth != width || frame.PixelHeight != height) return null;
        token.ThrowIfCancellationRequested();
        var crop = new CroppedBitmap(frame, new Int32Rect(area.X, area.Y, area.Width, area.Height));
        var converted = new FormatConvertedBitmap(crop, PixelFormats.Pbgra32, null, 0);
        // Detach the crop from the decoder and its stream before posting to WPF.
        var pixels = new WriteableBitmap(converted);
        token.ThrowIfCancellationRequested();
        pixels.Freeze();
        return pixels;
    }
}
