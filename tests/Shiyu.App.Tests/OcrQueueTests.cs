using System.Collections.Concurrent;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// 图里的字（评审 2026-10-16 F-07 / 10WH）：实时图与补认分两条队列，单 worker 先做实时图；
/// 点击「复制图中文字」等同一把 OCR 锁并重查缓存。用可注入识别器替代真实 Windows OCR，不依赖语言包。
/// </summary>
[CollectionDefinition("Ocr queue", DisableParallelization = true)]
public sealed class OcrQueueCollection;

[Collection("Ocr queue")]
public sealed class OcrQueueTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("shiyu-ocr-queue-").FullName;
    private readonly List<Action> _cleanup = [];

    public void Dispose()
    {
        foreach (var action in _cleanup.AsEnumerable().Reverse())
        {
            try { action(); } catch (Exception) { /* best effort cleanup */ }
        }

        ImageText.RecognizerOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private (EntryStore Store, AppShell Shell, OcrModule Module) Create(
        TimeSpan backfillDelay, TimeSpan backfillPace, ExclusionPolicy? exclusions = null)
    {
        var store = EntryStore.Open(":memory:");
        _cleanup.Add(store.Dispose);
        var shell = new AppShell
        {
            SettingsStore = null!,
            MessageWindow = null!,
            Store = store,
            Icons = null!,
            FileIcons = null!,
            FileProbe = null!,
            Images = null!,
            Theme = null!,
            Exclusions = exclusions ?? new ExclusionPolicy(),
            IsProbe = true,
        };
        var module = new OcrModule(backfillDelay, backfillPace);
        _cleanup.Add(module.Shutdown);
        return (store, shell, module);
    }

    private Entry SeedImage(EntryStore store, int marker, DateTimeOffset at)
    {
        var path = Path.Combine(_dir, $"img-{marker}.png");
        File.WriteAllBytes(path, [(byte)marker, 1, 2, 3]);
        return store.AppendImage($"图片 {marker}", [9], path, "fixture", at);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"timed out waiting for {what}");
            }

            await Task.Delay(5);
        }
    }

    private sealed class Gate
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task A_live_image_is_recognised_before_the_queued_backfill_items()
    {
        var order = new ConcurrentQueue<int>();
        var active = 0;
        var maxActive = 0;
        var firstBackfill = new Gate();
        ImageText.RecognizerOverride = async image =>
        {
            var running = Interlocked.Increment(ref active);
            try
            {
                if (running > 1) throw new InvalidOperationException("two OCR calls overlapped");
                maxActive = Math.Max(maxActive, running);
                var marker = image[0];
                order.Enqueue(marker);
                if (marker == 13)
                {
                    firstBackfill.Started.TrySetResult();
                    await firstBackfill.Release.Task;
                }

                await Task.Delay(5);
                return $"text-{marker}";
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };

        var (store, shell, module) = Create(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(150));
        var now = DateTimeOffset.UtcNow;
        var oldest = SeedImage(store, 10, now);
        SeedImage(store, 11, now.AddMinutes(1));
        SeedImage(store, 12, now.AddMinutes(2));
        var newest = SeedImage(store, 13, now.AddMinutes(3));

        module.Start(shell);
        await firstBackfill.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var live = SeedImage(store, 99, now.AddMinutes(4));
        Assert.True(module.QueueLive(live.Id, [99, 1, 2, 3]));
        firstBackfill.Release.TrySetResult();

        await Until(() => store.Get(live.Id)?.OcrText == "text-99", "live OCR result");
        await Until(() => store.Get(oldest.Id)?.OcrText == "text-10", "backfill completion");

        Assert.Equal([13, 99, 12, 11, 10], order.ToArray());
        Assert.Equal(1, maxActive);
        Assert.Equal("text-13", store.Get(newest.Id)!.OcrText);
    }

    [Fact]
    public async Task Clicking_while_background_ocr_is_in_flight_reuses_the_result_it_wrote()
    {
        var calls = 0;
        var gate = new Gate();
        ImageText.RecognizerOverride = async image =>
        {
            Interlocked.Increment(ref calls);
            if (image[0] == 21)
            {
                gate.Started.TrySetResult();
                await gate.Release.Task;
            }

            return $"text-{image[0]}";
        };

        var (store, shell, module) = Create(TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(10));
        var image = SeedImage(store, 21, DateTimeOffset.UtcNow);
        module.Start(shell);
        Assert.True(module.QueueLive(image.Id, [21, 1, 2, 3]));
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var click = module.TextOfAsync(image.Id);
        gate.Release.TrySetResult();

        var read = await click.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("text-21", read.Text);
        Assert.Null(read.Problem);
        Assert.Equal("text-21", store.Get(image.Id)!.OcrText);
        // Background recognised it; the click re-read the store after taking the gate instead of running OCR again.
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_cached_result_is_returned_without_starting_the_engine()
    {
        var calls = 0;
        ImageText.RecognizerOverride = image =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>($"text-{image[0]}");
        };

        var (store, shell, module) = Create(TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(10));
        var image = SeedImage(store, 31, DateTimeOffset.UtcNow);
        store.SetOcrText(image.Id, "already recognised");
        module.Start(shell);

        var read = await module.TextOfAsync(image.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("already recognised", read.Text);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_broken_image_is_kept_as_empty_text_and_never_retried()
    {
        var calls = 0;
        ImageText.RecognizerOverride = image =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(null);
        };

        var (store, shell, module) = Create(TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(10));
        var image = SeedImage(store, 41, DateTimeOffset.UtcNow);
        module.Start(shell);
        Assert.True(module.QueueLive(image.Id, [41, 1, 2, 3]));

        await Until(() => store.Get(image.Id)?.OcrText == "", "empty OCR result stored");
        var click = await module.TextOfAsync(image.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("", click.Text);
        Assert.Equal(1, calls);
    }
}
