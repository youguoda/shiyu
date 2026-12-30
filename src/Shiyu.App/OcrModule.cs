using System.IO;
using System.Threading.Channels;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>空串是已识别但没有可复制的文字；读不到图片或缺语言包时单独说明原因。</summary>
internal readonly record struct OcrRead(string? Text, string? Problem = null);

/// <summary>
/// 图里的字（评审 2026-10-16 F-07）：新记下的图在后台认字，记进库、进全文索引，复制过的截图搜其中的词也搜得到；
/// 启动一分钟后，再把最近还没认过的图补上（一张一张来，每张之间歇一下，不和用户抢机器）。
///
/// 认出来的字过一遍排除名单的内容规则——排除名单说"这种东西别存"，截图里的也一样。全在线程池上，界面线程不碰。
/// 这台机器没有可用的识别语言就什么都不做。
/// </summary>
internal sealed partial class OcrModule
{
    /// <summary>启动后补认最近多少张：更早的图搜得少，留给用户需要时再说（「复制图中文字」会当场认）。</summary>
    private const int BackfillLimit = 200;

    private static readonly TimeSpan BackfillDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BackfillPace = TimeSpan.FromMilliseconds(500);

    // 实时图（刚复制的，带整张 PNG 字节）与补认（旧图，只带路径）各走一条队列：
    // 补认一次写 200 条，若和实时图共用一个 FIFO，新复制的图要排在它们后面（实测 104.5 s 才轮到）。
    // 单 worker 先读实时队列、空了才一张一张做补认；不能用两个 worker 并发调 OCR 引擎。
    private readonly Channel<(long Id, byte[] Png)> _live =
        Channel.CreateUnbounded<(long, byte[])>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Channel<(long Id, string Path)> _backfill =
        Channel.CreateUnbounded<(long, string)>(new UnboundedChannelOptions { SingleReader = true });

    // 两条队列共用一个唤醒信号：worker 是唯一读者，不能在两条 channel 上各挂一个 WaitToReadAsync。
    private readonly Channel<bool> _wake =
        Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });

    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _backfillDelay;
    private readonly TimeSpan _backfillPace;
    private AppShell? _shell;

    public OcrModule() : this(BackfillDelay, BackfillPace)
    {
    }

    /// <summary>测试用：缩短补认的启动延迟与张间停顿；产品始终用上面的常量。</summary>
    internal OcrModule(TimeSpan backfillDelay, TimeSpan backfillPace)
    {
        _backfillDelay = backfillDelay;
        _backfillPace = backfillPace;
    }

    public void Start(AppShell shell)
    {
        _shell = shell;
        if (!ImageText.Available)
        {
            return;
        }

        if (shell.Pipeline is { } pipeline)
        {
            pipeline.ImageRecorded += (id, png) => QueueLive(id, png);
        }

        _ = Task.Run(() => WorkAsync(_stop.Token));
        _ = Task.Run(() => BackfillAsync(_stop.Token));
    }

    public void Shutdown()
    {
        _stop.Cancel();
        _live.Writer.TryComplete();
        _backfill.Writer.TryComplete();
        _wake.Writer.TryComplete();
    }

    /// <summary>实时图（刚复制完、PNG 已在手里）进优先队列；测试直接调它来避免搭整套剪贴板流水线。</summary>
    internal bool QueueLive(long id, byte[] png)
    {
        if (!_live.Writer.TryWrite((id, png)))
        {
            return false;
        }

        _wake.Writer.TryWrite(true);
        return true;
    }

    /// <summary>
    /// 窄条「复制图中文字」：认过就用存下的；还没认（新图还在排队、或更早的图）就当场认一次，认完也记进库。
    /// 查库、访问原图路径和解码都在后台，数据目录可能在慢盘上。
    /// </summary>
    public Task<OcrRead> TextOfAsync(long id) => Task.Run(() => ReadAsync(id, ImageText.Available));

    private async Task<OcrRead> ReadAsync(long id, bool available)
    {
        var shell = _shell!;
        if (shell.Store.Get(id) is not { Kind: EntryKind.Image } entry)
        {
            return new(null, "这张图片已不在历史中");
        }

        if (entry.OcrText is { } known)
        {
            return new(known);
        }

        if (entry.OriginalPath is not { Length: > 0 } path)
        {
            return new(null, "原图已清理，只剩缩略图，无法识别");
        }

        if (!available)
        {
            return new(null, "请先安装 Windows 文字识别语言包");
        }

        try
        {
            // 与后台认字共用 ImageText 的独占锁：如果后台正在认同一张图，等它认完；
            // 拿到锁后先重查库里是否已经写回——有就直接用，不必再认一遍（省 CPU，点击少等一次 OCR）。
            return await ImageText.ExclusiveAsync(async () =>
            {
                if (shell.Store.Get(id) is not { Kind: EntryKind.Image } current)
                {
                    return new OcrRead(null, "这张图片已不在历史中");
                }

                if (current.OcrText is { } cached)
                {
                    return new OcrRead(cached);
                }

                if (current.OriginalPath is not { Length: > 0 } currentPath)
                {
                    return new OcrRead(null, "原图已清理，只剩缩略图，无法识别");
                }

                var bytes = await File.ReadAllBytesAsync(currentPath);
                return new OcrRead(await RecognizeAndKeepLockedAsync(id, bytes));
            });
        }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException)
        {
            // expected: retention or an external cleanup can remove the file after the database read.
            return new(null, "找不到原图，无法识别");
        }
    }

    private async Task WorkAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                // 实时图永远先于补认：补认队列里即使已有 200 条，也先把手上的图认完就轮到新图。
                if (_live.Reader.TryRead(out var live))
                {
                    await ProcessAsync(live.Id, live.Png, null, stop);
                    continue;
                }

                if (_backfill.Reader.TryRead(out var backfill))
                {
                    await ProcessAsync(backfill.Id, null, backfill.Path, stop);
                    // 补认的旧图一张一张来，不和用户抢机器；刚复制的图不等。
                    await Task.Delay(_backfillPace, stop);
                    continue;
                }

                if (!await _wake.Reader.WaitToReadAsync(stop))
                {
                    break;
                }

                while (_wake.Reader.TryRead(out _))
                {
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // expected: 退出时收工。
        }
    }

    private async Task ProcessAsync(long id, byte[]? png, string? path, CancellationToken stop)
    {
        try
        {
            stop.ThrowIfCancellationRequested();
            var bytes = png ?? (path is not null && File.Exists(path) ? await File.ReadAllBytesAsync(path, stop) : null);
            if (bytes is not null)
            {
                await RecognizeAndKeepAsync(id, bytes);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            // 一张图出问题不拖累后面的；原因留一行日志（不含内容）。
            Log.Event(LogEvent.OcrFailed, failure, ("background", 1));
        }
    }

    private async Task BackfillAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(_backfillDelay, stop);
            foreach (var (id, path) in _shell!.Store.ImagesAwaitingText(BackfillLimit))
            {
                if (_backfill.Writer.TryWrite((id, path)))
                {
                    _wake.Writer.TryWrite(true);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // expected: 还没到补认的时候就退出了。
        }
    }

    /// <summary>
    /// 认一张、记下。认不了（图坏了）也记成空串：坏图不该每次启动都再认一遍。命中排除名单内容规则的字不留。
    /// </summary>
    private async Task<string?> RecognizeAndKeepAsync(long id, byte[] png) =>
        await ImageText.ExclusiveAsync(async () =>
        {
            // 等锁的这段时间里，用户可能已经点过「复制图中文字」并认完写回；也有可能是同一张图
            // 的重复项。已经认过就不再花一次 OCR。
            if (_shell!.Store.Get(id) is not { Kind: EntryKind.Image } entry)
            {
                return null;
            }

            if (entry.OcrText is { } known)
            {
                return known;
            }

            return await RecognizeAndKeepLockedAsync(id, png);
        });

    /// <summary>已持有 <see cref="ImageText.ExclusiveAsync"/> 的锁时调用：识别、排除名单、写回库。</summary>
    private async Task<string?> RecognizeAndKeepLockedAsync(long id, byte[] png)
    {
        var shell = _shell!;
        var text = await ImageText.RecognizeLockedAsync(png) ?? string.Empty;
        if (text.Length > 0 && shell.Exclusions.Excludes(new ClipboardSnapshot(text, null, false)))
        {
            text = string.Empty;
        }

        shell.Store.SetOcrText(id, text);
        return text;
    }
#if DEBUG
    /// <summary>
    /// 探针命令 ocr（评审 2026-10-16 F-07）：先画一张写着「拾语测试 12345」的 PNG，当场认一遍——字认得回来；
    /// 再开着输入优先级的探针（每 25 ms 投一个空活，量它等了多久）连认 6 张，界面线程不该被识别拖住。
    /// 判断在这里做完，日志只有真假与毫秒（脚本只认 ASCII）。
    /// </summary>
    internal async void ProbeOcr()
    {
        var log = new System.Text.StringBuilder();
        try
        {
            var png = RenderProbeImage("拾语测试 12345");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var text = await ImageText.RecognizeAsync(png);
            watch.Stop();
            log.AppendLine(FormattableString.Invariant(
                $"real|available={ImageText.Available}|ok={text?.Contains("12345") == true && text!.Contains("测试")}|ms={watch.Elapsed.TotalMilliseconds:F0}"));

            var latencies = new List<double>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var stop = new CancellationTokenSource();
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            var pinger = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var posted = clock.ElapsedTicks;
                    await dispatcher.InvokeAsync(
                        () => latencies.Add((clock.ElapsedTicks - posted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency),
                        System.Windows.Threading.DispatcherPriority.Input);
                    try { await Task.Delay(25, stop.Token); }
                    catch (OperationCanceledException) { }
                }
            });

            // 识别跑满一整个窗口（一张接一张），探针全程都在量——六张热图几十毫秒就完了，
            // 量不出任何东西（2026-10-17 首跑只等到 1 个 ping）。
            await Task.Run(async () =>
            {
                while (clock.ElapsedMilliseconds < 1200)
                {
                    await ImageText.RecognizeAsync(png);
                }
            });
            stop.Cancel();
            await pinger;

            latencies.Sort();
            log.AppendLine(FormattableString.Invariant(
                $"latency|pings={latencies.Count}|max={(latencies.Count > 0 ? latencies[^1] : 0):F1}"));
        }
        catch (Exception failure)
        {
            // expected: 探针把异常写进自己的日志（脚本据此判 FAIL），吞下是为了日志照样落地。
            log.AppendLine(FormattableString.Invariant($"error|type={failure.GetType().Name}"));
        }

        log.AppendLine("done");
        System.IO.File.WriteAllText(System.IO.Path.Combine(DebugOverrides.ProbeDirectory!, "ocr.log"), log.ToString());
    }

    /// <summary>探针用的测试图：白底黑字一行，渲染成 PNG。</summary>
    private static byte[] RenderProbeImage(string line)
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(System.Windows.Media.Brushes.White, null, new System.Windows.Rect(0, 0, 640, 160));
            var text = new System.Windows.Media.FormattedText(
                line,
                System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),
                System.Windows.FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface("Microsoft YaHei"),
                48,
                System.Windows.Media.Brushes.Black,
                1.25);
            context.DrawText(text, new System.Windows.Point(24, 48));
        }

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(640, 160, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
#endif
}
