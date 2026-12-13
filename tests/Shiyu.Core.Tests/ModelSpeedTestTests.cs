using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class ModelSpeedTestTests
{
    private static readonly ProviderPreset Preset = ProviderPresets.Find("kimi")!;
    private static readonly ServiceForm Form = new(new AppSettings(), Preset.BaseUrl, Preset.DefaultModel, "sample-only");
    private const string Answer = """{"choices":[{"delta":{"content":"会议"}}]}""";

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private sealed class Pieces(Clock clock, params (int At, string Frame)[] pieces) : MemoryStream
    {
        private int _index;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index == pieces.Length) return ValueTask.FromResult(0);
            var (at, frame) = pieces[_index++];
            clock.Milliseconds = at;
            return ValueTask.FromResult(Encoding.UTF8.GetBytes(frame + "\n\n", buffer.Span));
        }
    }

    [Fact]
    public async Task Headers_keepalive_reasoning_body_render_and_finish_are_distinct()
    {
        var clock = new Clock();
        using var stream = new Pieces(clock,
            (25, ": keep-alive"),
            (50, """data: {"choices":[{"delta":{"reasoning_content":"not body"}}]}"""),
            (60, """data: {"choices":[{"delta":{"content":" \n\u200b"}}]}"""),
            (105, "data: " + Answer),
            (142, """data: {"choices":[{"delta":{"content":"九点开始。"}}]}"""),
            (160, "data: [DONE]"));
        var handler = new ScriptedHandler(_ =>
        {
            clock.Milliseconds = 10;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        });
        using var http = new HttpClient(handler);
        var run = new ModelSpeedTest(clock);
        var seen = new List<string>();
        var result = await run.RunAsync(Form, Preset, http, text =>
        {
            seen.Add(text);
            clock.Milliseconds = 119;
            run.MarkRendered();
        });
        Assert.Null(result.Error);
        Assert.Equal(["会议"], seen);
        Assert.Equal(TimeSpan.FromMilliseconds(25), result.FirstPacket);
        Assert.Equal(TimeSpan.FromMilliseconds(105), result.FirstText);
        Assert.Equal(TimeSpan.FromMilliseconds(119), run.Rendered);
        Assert.Equal(TimeSpan.FromMilliseconds(160), result.Completed);
        run.MarkRendered();
        Assert.Equal(TimeSpan.FromMilliseconds(119), run.Rendered);
        var wire = JsonNode.Parse(Assert.Single(handler.Requests).Body!)!;
        Assert.True((bool)wire["stream"]!);
        Assert.Null(wire["temperature"]);
        Assert.Equal("disabled", (string?)wire["thinking"]?["type"]);
        Assert.Equal(ModelSpeedTest.Sample, (string?)wire["messages"]?[1]?["content"]);
        Assert.DoesNotContain("not body", result.ToString());
    }

    [Fact]
    public async Task A_buffered_response_can_end_before_the_first_frame()
    {
        var clock = new Clock();
        var run = new ModelSpeedTest(clock);
        using var http = new HttpClient(new ScriptedHandler(_ => BackendTransport.Stream(Answer, "[DONE]")));
        run.MarkRendered();
        var result = await run.RunAsync(Form, null, http, _ => { });
        Assert.Null(result.Error);
        Assert.Null(run.Rendered);
        Assert.Equal(TimeSpan.Zero, result.Completed);
        clock.Milliseconds = 35;
        run.MarkRendered();
        Assert.Equal(TimeSpan.FromMilliseconds(35), run.Rendered);
    }

    [Theory]
    [InlineData(429, "频繁")]
    [InlineData(503, "暂时")]
    [InlineData(401, "密钥")]
    [InlineData(404, "模型")]
    public async Task A_measurement_never_retries_or_displays_server_error_content(int code, string hint)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage((HttpStatusCode)code)
        {
            Content = new StringContent("private response content"),
        });
        using var http = new HttpClient(handler);
        var result = await new ModelSpeedTest().RunAsync(Form, null, http, _ => Assert.Fail());
        Assert.Single(handler.Requests);
        Assert.Contains(hint, result.Error);
        Assert.DoesNotContain("private", result.ToString());
        Assert.Null(result.Completed);
        Assert.Null(result.FirstText);
    }

    [Fact]
    public async Task A_different_provider_or_invalid_url_never_sends()
    {
        var saved = new AppSettings { BackendBaseUrl = "https://other.invalid" }.WithApiKey("fixture");
        var handler = new ScriptedHandler(_ => BackendTransport.Stream(Answer, "[DONE]"));
        using var http = new HttpClient(handler);
        foreach (var form in new[] { Form with { Saved = saved, TypedKey = "" }, Form with { BaseUrl = "wrong" },
            Form with { BaseUrl = "https://example.invalid?query" }, Form with { Model = " " } })
        {
            var result = await new ModelSpeedTest().RunAsync(form, Preset, http, _ => Assert.Fail());
            Assert.NotNull(result.Error);
            Assert.Null(result.FirstPacket);
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Editing_the_model_uses_the_same_custom_request_as_a_translation()
    {
        var handler = new ScriptedHandler(_ => BackendTransport.Stream(Answer, "[DONE]"));
        using var http = new HttpClient(handler);
        var form = Form with { Model = "custom" };
        var result = await new ModelSpeedTest().RunAsync(form, Preset, http, _ => { });
        Assert.Null(result.Error);
        using var backend = new OpenAiCompatibleBackend(form.Options, http);
        await foreach (var _ in backend.TranslateAsync(new TranslationRequest(ModelSpeedTest.Sample, "Chinese"), default)) { }
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[1].Body, handler.Requests[0].Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Neither_empty_nor_truncated_output_counts_as_complete(bool empty)
    {
        using var http = new HttpClient(new ScriptedHandler(_ => empty
            ? BackendTransport.Stream("""{"choices":[{"delta":{"reasoning_content":"ignored"}}]}""", "[DONE]")
            : BackendTransport.Stream(Answer)));
        var result = await new ModelSpeedTest().RunAsync(Form, null, http, _ => { });
        Assert.NotNull(result.FirstPacket);
        Assert.Equal(empty, result.FirstText is null);
        Assert.Null(result.Completed);
        Assert.Contains(empty ? "正文" : "结束", result.Error);
    }

    [Fact]
    public async Task A_stop_after_the_first_word_wins_even_if_the_entire_response_was_buffered()
    {
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new ScriptedHandler(_ => BackendTransport.Stream(Answer, "[DONE]")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ModelSpeedTest().RunAsync(Form, null, http, _ => stop.Cancel(), stop.Token));
    }

    [Theory]
    [InlineData("""{"usage":{"completion_tokens":12}}""", 12)]
    [InlineData("""{"usage":{"total_tokens":17}}""", null)]
    [InlineData("""{"usage":{"completion_tokens":-2}}""", null)]
    [InlineData("""{"usage":{"completion_tokens":"unknown"}}""", null)]
    public async Task Only_actual_reported_completion_usage_counts(string usage, int? expected)
    {
        using var http = new HttpClient(new ScriptedHandler(_ =>
            BackendTransport.Stream(Answer, Answer, usage, "[DONE]")));
        var result = await new ModelSpeedTest().RunAsync(Form, null, http, _ => { });
        Assert.Equal(expected, result.CompletionTokens);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("{opaque")]
    [InlineData("""{"choices":"opaque"}""")]
    [InlineData("""{"error":{"message":"opaque"}}""")]
    [InlineData("""{"choices":[{"finish_reason":"length"}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"content_filter"}]}""")]
    public async Task An_abnormal_finish_even_with_done_is_not_a_sample(string frame)
    {
        using var http = new HttpClient(new ScriptedHandler(_ => BackendTransport.Stream(Answer, frame, "[DONE]")));
        var result = await new ModelSpeedTest().RunAsync(Form, null, http, _ => { });
        Assert.NotNull(result.Error);
        Assert.Null(result.Completed);
        Assert.DoesNotContain("opaque", result.ToString());
    }

    [Theory]
    [InlineData(true, "超时")]
    [InlineData(false, "连接中断")]
    public async Task A_stall_and_a_broken_stream_preserve_the_first_byte_but_not_a_success(bool stall, string expected)
    {
        using var http = new HttpClient(new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BrokenStream(stall)),
        }));
        var result = await new ModelSpeedTest().RunAsync(Form, null, http, _ => Assert.Fail());
        Assert.Contains(expected, result.Error);
        Assert.NotNull(result.FirstPacket);
        Assert.Null(result.FirstText);
        Assert.Null(result.Completed);
    }

    private sealed class BrokenStream(bool stall) : MemoryStream
    {
        private int _reads;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ == 0) return ValueTask.FromResult(Encoding.UTF8.GetBytes(": ping\n\n", buffer.Span));
            if (stall) throw new OperationCanceledException();
            throw new IOException("fixture");
        }
    }
}
