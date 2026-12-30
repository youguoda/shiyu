using System.Runtime.InteropServices.WindowsRuntime;
using Shiyu.Core;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Shiyu.Windows;

/// <summary>
/// 离线文字识别（评审 2026-10-16 F-07）：<c>Windows.Media.Ocr</c>，按用户的系统语言挑识别器（中文系统认中文，
/// 也认拉丁字母），不联网。解码、识别全在调用方的后台线程上，不碰界面线程。超过识别器上限的大图先等比缩小。
/// 没有可用的识别语言、图坏了，都只是 null——识别是锦上添花，失败不该打扰谁。
///
/// Windows 的 <c>OcrEngine</c> 单例不允许两个 <c>RecognizeAsync</c> 同时在飞（第二个直接抛
/// <c>COMException: Another RecognizeAsync operation is already running!</c>，以前被吞成 null，
/// 用户看到「没有认出文字」）。所以本类所有识别都从 <see cref="OcrGate"/> 排队：
/// 后台补认、窄条「复制图中文字」、「翻译剪贴板图片」共用同一把锁。
/// </summary>
public static class ImageText
{
    private static readonly SemaphoreSlim OcrGate = new(1, 1);

    private static readonly Lazy<OcrEngine?> Engine = new(() =>
    {
        try
        {
            return OcrEngine.TryCreateFromUserProfileLanguages()
                ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(engine => engine is not null);
        }
        catch (Exception)
        {
            // expected: 精简版系统没有识别组件——当作没有。
            return null;
        }
    });

    /// <summary>测试的隔离手段（同 <see cref="Log"/> 的 Detach）：替换真实引擎，让无语言包的 CI 也能验证并发串行；产品代码不设置。</summary>
    internal static Func<byte[], Task<string?>>? RecognizerOverride { get; set; }

    /// <summary>这台机器能不能识别（有没有可用的识别语言）。</summary>
    public static bool Available => RecognizerOverride is not null || Engine.Value is not null;

    /// <summary>识别一张图（PNG / JPEG / BMP 字节）里的文字：一行一行；没有字是空串，做不了是 null。</summary>
    public static Task<string?> RecognizeAsync(byte[] image)
        => ExclusiveAsync(() => RecognizeLockedAsync(image));

    /// <summary>
    /// 同一时刻只跑一件 OCR 相关的活（解码 + 识别；调用方要把结果落库也可以包进来，好让排队的下一次调用
    /// 拿到锁后立刻看到）。<c>finally</c> 里放锁：工作抛异常也不会把引擎锁死。
    /// </summary>
    internal static async Task<T> ExclusiveAsync<T>(Func<Task<T>> work)
    {
        await OcrGate.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            OcrGate.Release();
        }
    }

    /// <summary>
    /// 识别一张图。调用方必须已持有 <see cref="ExclusiveAsync"/> 的独占权；只给 <c>OcrModule</c> 在同一把锁里
    /// 做「重查缓存 → 识别 → 写回」。图坏了、格式不认：留一行日志（不含内容），照契约给 null。
    /// </summary>
    internal static async Task<string?> RecognizeLockedAsync(byte[] image)
    {
        if (image.Length == 0)
        {
            return null;
        }

        if (RecognizerOverride is { } recognizer)
        {
            try
            {
                return await recognizer(image);
            }
            catch (Exception failure)
            {
                Log.Event(LogEvent.OcrFailed, failure);
                return null;
            }
        }

        if (Engine.Value is not { } engine)
        {
            return null;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(image.AsBuffer());
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform();
            var longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            if (longest > OcrEngine.MaxImageDimension)
            {
                var scale = (double)OcrEngine.MaxImageDimension / longest;
                transform.ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale);
                transform.ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale);
            }

            using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            var result = await engine.RecognizeAsync(bitmap);
            return OcrText.JoinLines(result.Lines.Select(line => OcrText.JoinWords(line.Words.Select(word => word.Text))));
        }
        catch (Exception failure)
        {
            // 图坏了、格式不认：留一行日志（不含内容），照契约给 null。
            Log.Event(LogEvent.OcrFailed, failure);
            return null;
        }
    }
}
