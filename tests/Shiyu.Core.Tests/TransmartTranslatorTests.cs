using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 腾讯交互翻译（TranSmart）整段翻译器（票 41）。探针 2026-10-04 直连实测给出
/// 两条结论，这里的测试按它们写：source.lang 接受 "auto"（所以没有按文字系统
/// 推断源语言的那一支，也就没有"拉丁=英文"的已知局限）；text_list 里的空串
/// 原位返回、数组长度不变（所以空行直接发，不必本地剔除再回填）。
/// </summary>
public class TransmartTranslatorTests
{
    private static FreeEngineLanguage Lang(string name) => FreeEngineLanguages.Find(name)!;

    private static (TransmartTranslator Translator, ScriptedHandler Handler) Open(
        Func<JsonNode, HttpResponseMessage> respond)
    {
        var handler = FreeEngineWeb.Routed((_, body, _) => respond(JsonNode.Parse(body!)!));
        return (new TransmartTranslator(new HttpClient(handler)), handler);
    }

    private static JsonNode Sent(ScriptedHandler handler)
        => JsonNode.Parse(handler.Requests.Single().Body!)!;

    [Fact]
    public async Task The_request_has_the_shape_TranSmart_expects()
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.TencentTranslation("I'm leaving now."));

        var translated = await translator.TranslateAsync(
            "我先撤了哈", Lang("Chinese"), Lang("English"), CancellationToken.None);

        Assert.Equal("I'm leaving now.", translated);

        var (message, _) = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, message.Method);
        Assert.Equal(new Uri("https://transmart.qq.com/api/imt"), message.RequestUri);

        var sent = Sent(handler);
        Assert.Equal("auto_translation", (string?)sent["header"]!["fn"]);
        Assert.Equal("plain", (string?)sent["type"]);
        Assert.Equal("normal", (string?)sent["model_category"]);
        Assert.Equal("zh", (string?)sent["source"]!["lang"]);
        Assert.Equal("en", (string?)sent["target"]!["lang"]);
        Assert.Equal(["我先撤了哈"], sent["source"]!["text_list"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task An_unspecified_source_is_sent_as_auto()
    {
        // 探针实测：TranSmart 接受 auto。不猜文字系统，也就不会把法语当英语送。
        var (translator, handler) = Open(_ => FreeEngineWeb.TencentTranslation("Hallo"));

        await translator.TranslateAsync("Bonjour", null, Lang("German"), CancellationToken.None);

        Assert.Equal("auto", (string?)Sent(handler)["source"]!["lang"]);
        Assert.Equal("de", (string?)Sent(handler)["target"]!["lang"]);
    }

    [Theory]
    [InlineData("Chinese", "zh")]
    [InlineData("English", "en")]
    [InlineData("Japanese", "ja")]
    [InlineData("French", "fr")]
    public async Task A_declared_source_travels_as_its_tencent_code(string source, string code)
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.TencentTranslation("x"));

        await translator.TranslateAsync("text", Lang(source), Lang("Spanish"), CancellationToken.None);

        Assert.Equal(code, (string?)Sent(handler)["source"]!["lang"]);
        Assert.Equal("es", (string?)Sent(handler)["target"]!["lang"]);
    }

    [Fact]
    public async Task Lines_are_split_on_newlines_and_the_answer_is_joined_back_with_them()
    {
        var (translator, handler) = Open(request => FreeEngineWeb.TencentTranslation(
            request["source"]!["text_list"]!.AsArray().Select(node => ((string?)node)!.ToUpperInvariant()).ToArray()));

        var translated = await translator.TranslateAsync(
            "first\nsecond\nthird", null, Lang("English"), CancellationToken.None);

        Assert.Equal(
            ["first", "second", "third"],
            Sent(handler)["source"]!["text_list"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.Equal("FIRST\nSECOND\nTHIRD", translated);
    }

    [Fact]
    public async Task Blank_lines_keep_their_place()
    {
        // 探针实测：text_list 含空串时返回的数组长度不变、空串原位。段落间的空行
        // 因此原样往返，不必本地剔除再回填。
        var (translator, handler) = Open(request => FreeEngineWeb.TencentTranslation(
            request["source"]!["text_list"]!.AsArray().Select(node => ((string?)node)!.ToUpperInvariant()).ToArray()));

        var translated = await translator.TranslateAsync(
            "para one\n\npara two", null, Lang("English"), CancellationToken.None);

        Assert.Equal(
            ["para one", "", "para two"],
            Sent(handler)["source"]!["text_list"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.Equal("PARA ONE\n\nPARA TWO", translated);
    }

    [Fact]
    public async Task Windows_line_endings_are_normalised_before_splitting()
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.TencentTranslation("a", "b"));

        await translator.TranslateAsync("one\r\ntwo", null, Lang("English"), CancellationToken.None);

        Assert.Equal(
            ["one", "two"],
            Sent(handler)["source"]!["text_list"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task The_client_key_has_the_browser_shape_and_is_made_once_per_process()
    {
        var (first, handlerA) = Open(_ => FreeEngineWeb.TencentTranslation("x"));
        var (second, handlerB) = Open(_ => FreeEngineWeb.TencentTranslation("x"));

        await first.TranslateAsync("a", null, Lang("English"), CancellationToken.None);
        await second.TranslateAsync("b", null, Lang("English"), CancellationToken.None);

        var keyA = (string?)Sent(handlerA)["header"]!["client_key"];
        var keyB = (string?)Sent(handlerB)["header"]!["client_key"];

        // browser-chrome-130.0.0-Windows_10-{8 位随机}-{毫秒时间戳}
        Assert.Matches(new Regex(@"^browser-chrome-130\.0\.0-Windows_10-[a-z0-9]{8}-\d{13}$"), keyA);
        Assert.Equal(keyA, keyB);
    }

    [Theory]
    [InlineData("a\nb\nc", """{"auto_translation":["only one"]}""")]
    [InlineData("a", """{"auto_translation":["one","two"]}""")]
    [InlineData("a\nb", """{"auto_translation":["one"," "]}""")]
    [InlineData("a\n\nb", """{"auto_translation":["one","inserted","two"]}""")]
    [InlineData("a", """{"header":{"ret_code":"error"},"auto_translation":["partial"]}""")]
    [InlineData("a", """{"header":{"ret_code":null},"auto_translation":["partial"]}""")]
    public async Task A_missing_line_or_explicit_refusal_is_not_a_complete_translation(string text, string response)
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.Json(response));
        await Assert.ThrowsAsync<FreeEngineException>(() =>
            translator.TranslateAsync(text, null, Lang("English"), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_incomplete_fallback_keeps_previous_chunks_but_does_not_report_success()
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.TencentTranslation("incomplete"));
        var primary = new ScriptedTranslator((_, n, _) => n == 1
            ? Task.FromResult("已完成。") : throw new FreeEngineException("primary failed"));
        var health = new FreeEngineHealth(TimeProvider.System);
        var status = new FreeEngineStatus(health, TimeProvider.System);
        var backend = new FreeEngineBackend(primary, translator, health, firstChunkChars: 6, status: status);
        var session = new TranslationSession(backend);
        await session.RunAsync(new TranslationRequest("first.\nsecond\nthird", "Chinese"));
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal("已完成。", session.Text);
        Assert.Single(handler.Requests);
        Assert.Contains("不完整", session.Error);
        Assert.Contains(status.Describe(), line => line.Contains("不完整"));
        Assert.DoesNotContain(status.Describe(), line => line.Contains("上次成功"));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(429)]
    public async Task A_busy_service_with_or_without_http_error_pauses_without_replaying_the_text(int code)
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.Json(
            """{"header":{"ret_code":"busy"},"auto_translation":["discard this"]}""", (HttpStatusCode)code));
        var now = DateTimeOffset.Parse("2026-12-13T12:00:00Z");
        var clock = new TestClock(now);
        var health = new FreeEngineHealth(clock);
        var status = new FreeEngineStatus(health, clock);
        var primary = new ScriptedTranslator((_, _, _) => throw new TimeoutException());
        var session = new TranslationSession(new FreeEngineBackend(primary, translator, health, status: status));
        var request = new TranslationRequest("do not log this", "Chinese");
        await session.RunAsync(request);
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Empty(session.Text);
        Assert.Contains("繁忙", session.Error);
        Assert.Contains(status.Describe(), line => line.Contains("繁忙"));
        Assert.DoesNotContain(status.Describe(), line => line.Contains("do not log") || line.Contains("discard"));
        Assert.Equal(now.AddMinutes(5), health.Cooldowns.Bing);
        Assert.Equal(now.AddSeconds(30), health.Cooldowns.Tencent);
        clock.Advance(TimeSpan.FromSeconds(29));
        await session.RunAsync(request);
        Assert.Contains("暂停", session.Error);
        Assert.DoesNotContain("刚刚超时", session.Error);
        Assert.Single(handler.Requests);
        Assert.Equal(1, primary.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await session.RunAsync(request);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A_late_timeout_cannot_shorten_another_requests_backoff()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var health = new FreeEngineHealth(clock);
        health.MarkBingUnhealthy();
        var status = new FreeEngineStatus(health, clock);
        var (translator, handler) = Open(_ =>
        {
            var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            unavailable.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return unavailable;
        });
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TranslationSession(new FreeEngineBackend(ScriptedTranslator.Failing(),
            new ScriptedTranslator((_, _, _) => waiting.Task), health, status: status));
        var request = new TranslationRequest("first", "Chinese");
        var first = late.RunAsync(request);
        var current = new TranslationSession(new FreeEngineBackend(ScriptedTranslator.Failing(), translator, health, status: status));
        await current.RunAsync(request);
        clock.Advance(TimeSpan.FromSeconds(15));
        waiting.SetException(new TimeoutException());
        await first;
        Assert.Equal(TimeSpan.FromSeconds(105), status.Snapshot().RefreshAfter);
        clock.Advance(TimeSpan.FromSeconds(31));
        await current.RunAsync(request);
        Assert.Contains("暂停", current.Error);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(false, 90, 90)]
    [InlineData(true, 90, 90)]
    [InlineData(true, -10, 30)]
    [InlineData(false, 1, 30)]
    public async Task A_rate_limit_respects_the_longer_of_the_local_pause_and_retry_after(
        bool absolute, int delaySeconds, int expectedSeconds)
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        var health = new FreeEngineHealth(clock);
        var status = new FreeEngineStatus(health, clock);
        var (translator, handler) = Open(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = absolute
                ? new(now.AddSeconds(delaySeconds))
                : new(TimeSpan.FromSeconds(delaySeconds));
            return response;
        });
        var backend = new FreeEngineBackend(ScriptedTranslator.Failing(), translator, health, status: status);
        var request = new TranslationRequest("test", "Chinese");
        var session = new TranslationSession(backend);
        await session.RunAsync(request);
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), status.Snapshot().RefreshAfter);
        clock.Advance(TimeSpan.FromSeconds(expectedSeconds - 1));
        await session.RunAsync(request);
        Assert.Single(handler.Requests);
        clock.Advance(TimeSpan.FromSeconds(1));
        await session.RunAsync(request);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Http_errors_are_failures(HttpStatusCode status)
    {
        var (translator, handler) = Open(_ => FreeEngineWeb.Json(string.Empty, status));

        await Assert.ThrowsAsync<FreeEngineException>(() => translator.TranslateAsync(
            "text", null, Lang("English"), CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task The_chunk_deadline_cancels_an_actual_pending_http_send_without_retry()
    {
        var handler = new HangingHandler();
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var backend = new FreeEngineBackend(ScriptedTranslator.Failing(), new TransmartTranslator(http),
            new FreeEngineHealth(TimeProvider.System), chunkTimeout: TimeSpan.FromMilliseconds(60));
        var session = new TranslationSession(backend);

        await session.RunAsync(new TranslationRequest("hello", "Chinese")).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal(1, handler.Count);
        var raw = TranslationUserErrorMapper.Describe(session.Failure, session.Error).Raw;
        Assert.Contains("限时 60 毫秒，尚未收到响应头", raw);
    }

    private sealed class InterruptedBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new TaskCanceledException("body detail");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class HeldResponse(bool holdBody) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!holdBody)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new Body(this) };
        }

        private sealed class Body(HeldResponse owner) : HttpContent
        {
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                owner.Entered.TrySetResult();
                await owner.Release.Task;
                await stream.WriteAsync("""{"auto_translation":["late"]}"""u8.ToArray());
            }

            protected override bool TryComputeLength(out long length) { length = 0; return false; }
            protected override void Dispose(bool disposing)
            {
                if (disposing) owner.Disposed.TrySetResult();
                base.Dispose(disposing);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_uncooperative_transport_cannot_hold_the_window_after_stop_or_deadline(bool body, bool stop)
    {
        var handler = new HeldResponse(body);
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var health = new FreeEngineHealth(TimeProvider.System);
        health.MarkBingUnhealthy();
        var status = new FreeEngineStatus(health, TimeProvider.System);
        var backend = new FreeEngineBackend(ScriptedTranslator.Failing(), new TransmartTranslator(http), health,
            chunkTimeout: stop ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(150), status: status);
        var session = new TranslationSession(backend);
        using var cancel = new CancellationTokenSource();
        var pending = session.RunAsync(new TranslationRequest("hello", "Chinese"), cancel.Token);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop) await cancel.CancelAsync();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(stop ? TranslationState.Cancelled : TranslationState.Failed, session.State);
            Assert.Equal(stop, health.Cooldowns.Tencent is null);
            if (stop) Assert.DoesNotContain(status.Describe(), line => line.Contains("上次失败"));
            else Assert.Contains(body ? "读取响应体" : "尚未收到响应头", session.Failure!.InnerException!.Message);
        }
        finally
        {
            handler.Release.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await handler.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(session.Text);
        Assert.DoesNotContain(status.Describe(), line => line.Contains("上次成功"));
    }

    [Theory]
    [InlineData(false, "尚未收到响应头")]
    [InlineData(true, "读取响应体")]
    public async Task The_timeout_identifies_the_last_completed_http_stage_without_logging_content(
        bool headersReceived, string expected)
    {
        var (translator, handler) = Open(_ => headersReceived
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new InterruptedBody() }
            : throw new TaskCanceledException("request detail"));
        var backend = new FreeEngineBackend(ScriptedTranslator.Failing(), translator,
            new FreeEngineHealth(TimeProvider.System));
        var session = new TranslationSession(backend);

        await session.RunAsync(new TranslationRequest("private text", "Chinese"));

        Assert.Equal(TranslationState.Failed, session.State);
        var raw = TranslationUserErrorMapper.Describe(session.Failure, session.Error).Raw;
        Assert.Contains(expected, raw);
        Assert.DoesNotContain("detail", raw);
        Assert.DoesNotContain("private text", raw);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_http_error_is_not_hidden_by_a_stalled_error_body()
    {
        var (translator, handler) = Open(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new InterruptedBody(),
        });

        var failure = await Assert.ThrowsAsync<FreeEngineException>(() => translator.TranslateAsync(
            "text", null, Lang("English"), CancellationToken.None));

        Assert.Contains("HTTP 429", failure.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"header":{"ret_code":"error"}}""")]
    [InlineData("""{"auto_translation":"not an array"}""")]
    [InlineData("""{"auto_translation":[1,2]}""")]
    [InlineData("""{"auto_translation":[]}""")]
    public async Task A_body_of_the_wrong_shape_is_a_failure(string body)
    {
        var (translator, _) = Open(_ => FreeEngineWeb.Json(body));

        await Assert.ThrowsAsync<FreeEngineException>(() => translator.TranslateAsync(
            "text", null, Lang("English"), CancellationToken.None));
    }
}
