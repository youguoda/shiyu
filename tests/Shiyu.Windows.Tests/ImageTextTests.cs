using System.Runtime.InteropServices;
using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

/// <summary>
/// Windows 的 <c>OcrEngine</c> 单例不允许两个 <c>RecognizeAsync</c> 同时在飞（第二个抛
/// <c>COMException: Another RecognizeAsync operation is already running!</c>，以前被 catch 成 null）。
/// 这里用可注入的识别器模拟那个引擎：一旦并发就抛同样的异常，验证 <see cref="ImageText"/> 的独占锁
/// 真正把并发调用排成一列；不依赖本机是否装了 OCR 语言包。
/// </summary>
[CollectionDefinition("Ocr engine", DisableParallelization = true)]
public sealed class OcrEngineCollection;

[Collection("Ocr engine")]
public sealed class ImageTextTests
{
    private static async Task WithRecognizer(Func<byte[], Task<string?>> recognizer, Func<Task> body)
    {
        ImageText.RecognizerOverride = recognizer;
        try
        {
            await body();
        }
        finally
        {
            ImageText.RecognizerOverride = null;
        }
    }

    [Fact]
    public async Task Two_concurrent_recognitions_are_serialised_and_both_return_the_same_text()
    {
        var active = 0;
        var maxActive = 0;
        var calls = 0;

        await WithRecognizer(async _ =>
        {
            var running = Interlocked.Increment(ref active);
            try
            {
                if (running > 1)
                {
                    throw new COMException("Another RecognizeAsync operation is already running!");
                }

                Interlocked.Increment(ref calls);
                var seen = Volatile.Read(ref maxActive);
                while (running > seen && Interlocked.CompareExchange(ref maxActive, running, seen) != seen)
                {
                    seen = Volatile.Read(ref maxActive);
                }

                await Task.Delay(80);
                return "拾语测试 12345";
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, async () =>
        {
            var first = ImageText.RecognizeAsync([1, 2, 3]);
            var second = ImageText.RecognizeAsync([1, 2, 3]);
            var results = await Task.WhenAll(first, second);

            Assert.Equal(2, results.Length);
            Assert.All(results, text => Assert.Equal("拾语测试 12345", text));
            Assert.Equal(1, maxActive);
            Assert.Equal(2, calls);
        });
    }

    [Fact]
    public async Task A_burst_of_concurrent_calls_never_enters_the_engine_together()
    {
        var active = 0;
        var maxActive = 0;
        var calls = 0;

        await WithRecognizer(async image =>
        {
            var running = Interlocked.Increment(ref active);
            try
            {
                if (running > 1)
                {
                    throw new COMException("Another RecognizeAsync operation is already running!");
                }

                Interlocked.Increment(ref calls);
                var seen = Volatile.Read(ref maxActive);
                while (running > seen && Interlocked.CompareExchange(ref maxActive, running, seen) != seen)
                {
                    seen = Volatile.Read(ref maxActive);
                }

                await Task.Delay(10);
                return $"text-{image[0]}";
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, async () =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 12)
                .Select(index => Task.Run(() => ImageText.RecognizeAsync([(byte)index, 1, 2]))));

            Assert.Equal(12, calls);
            Assert.Equal(1, maxActive);
            Assert.All(results, text => Assert.NotNull(text));
            Assert.Equal(Enumerable.Range(0, 12).Select(index => $"text-{index}").ToArray(),
                results.Select(text => text!).ToArray());
        });
    }

    [Fact]
    public async Task A_failed_recognition_releases_the_gate_and_keeps_the_null_contract()
    {
        var fail = true;
        await WithRecognizer(_ => fail
            ? throw new COMException("broken image")
            : Task.FromResult<string?>("recovered"), async () =>
        {
            Assert.Null(await ImageText.RecognizeAsync([1, 2, 3]));
            fail = false;
            Assert.Equal("recovered", await ImageText.RecognizeAsync([1, 2, 3]));
        });
    }

    [Fact]
    public async Task An_empty_image_is_null_without_touching_the_recogniser()
    {
        var calls = 0;
        await WithRecognizer(_ => { calls++; return Task.FromResult<string?>("never"); }, async () =>
        {
            Assert.Null(await ImageText.RecognizeAsync([]));
            Assert.Equal(0, calls);
        });
    }
}
