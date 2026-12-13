using System.Net;
using System.Text;

namespace Shiyu.Core.Tests;

public sealed class StreamBoundaryProperties
{
    private const string First = """{"choices":[{"delta":{"content":"开头"}}]}""";
    private const string Stop = """{"choices":[{"delta":{},"finish_reason":"stop"}]}""";
    private const string Reasoning = """{"choices":[{"delta":{"reasoning_content":"private"}}]}""";

    private sealed class Segmented(byte[] bytes, int size) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }

    private static async Task<List<string>> Read(byte[] bytes, int size)
    {
        using var stream = new Segmented(bytes, size);
        var frames = new List<string>();
        await foreach (var frame in ServerSentEvents.ReadDataAsync(stream)) frames.Add(frame);
        return frames;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public async Task Multiline_events_drop_only_the_optional_space_and_are_independent_of_byte_splits(string newline)
    {
        var data = string.Join(newline, "\ufeff: heartbeat", "id: 8", "data:   𠀀👩🏽‍💻", ": here",
            "data:\tb", "data:", "data:三", "", "event: message", "data", "", "data: [DONE]", "", "data: late");
        var bytes = Encoding.UTF8.GetBytes(data);
        for (int size = 1; size <= bytes.Length; size++)
            Assert.Equal(["  𠀀👩🏽‍💻\n\tb\n\n三", ""], await Read(bytes, size));
    }

    [Fact]
    public async Task Tolerant_event_reader_handles_arbitrary_bytes_and_long_unterminated_lines()
    {
        var random = new Random(121305);
        for (int i = 0; i < 256; i++)
        {
            var noise = new byte[random.Next(1024)];
            random.NextBytes(noise);
            byte[] data = [.. "data: "u8, .. noise, .. "\n\ndata: [DONE]\n\n"u8];
            Assert.Equal(await Read(data, 4096), await Read(data, 1 + i % 17));
        }
        var text = new string('文', 20_000);
        Assert.Equal([text], await Read(Encoding.UTF8.GetBytes("data: " + text), 257));
    }

    private static async Task<TranslationSession> Translate(byte[] bytes, int size = 4096,
        CancellationTokenSource? stopOnText = null)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new Segmented(bytes, size)),
        });
        using var http = new HttpClient(handler);
        using var backend = new OpenAiCompatibleBackend(BackendTransport.Configured(), http);
        var session = new TranslationSession(backend);
        session.Updated += () =>
        {
            if (session.State == TranslationState.Streaming && session.Text.Length > 0) stopOnText?.Cancel();
        };
        await session.RunAsync(new TranslationRequest("example", "Chinese") { SourceLanguage = "English" },
            stopOnText?.Token ?? default);
        Assert.Single(handler.Requests);
        return session;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public async Task Compatible_json_lines_multiline_json_and_bookkeeping_can_share_a_response(int size)
    {
        var body = "\ufeffdata: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\r\n"
            + $"data:{Reasoning}\ndata:{First}\n\n"
            + "data: {\"choices\": [\r\ndata: {\"delta\": {\"content\":\"👩🏽‍💻�\"}}\ndata: ]}\n\n"
            + $"data: {Stop}\n\ndata: {{\"choices\":[],\"usage\":{{\"completion_tokens\":7}}}}\n\n"
            + "data: [DONE]\r\n\r\ndata: corrupt";
        var session = await Translate(Encoding.UTF8.GetBytes(body), size);
        Assert.Equal(TranslationState.Finished, session.State);
        Assert.Equal("开头👩🏽‍💻�", session.Text);
        Assert.Null(session.Failure);
    }

    [Theory]
    [InlineData("{bad private")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"choices":42}""")]
    [InlineData("""{"choices":[null]}""")]
    [InlineData("""{"choices":[{"delta":{"content":123}}]}""")]
    [InlineData("""{"choices":[{"delta":{"content":"\uD800"}}]}""")]
    [InlineData("""{"choices":[{"delta":{"content":"private","content":"other"}}]}""")]
    public async Task Bad_data_between_valid_events_keeps_only_the_verified_prefix(string bad)
    {
        var body = $"data: {First}\n\ndata: {bad}\n\ndata: {First}\n\ndata: [DONE]\n\n";
        var session = await Translate(Encoding.UTF8.GetBytes(body));
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal("开头", session.Text);
        Assert.IsType<TranslationFailedException>(session.Failure);
        Assert.DoesNotContain("private", session.Failure.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4096)]
    public async Task Invalid_utf8_cannot_erase_the_previous_event_or_leak_into_output(int size)
    {
        byte[] bytes = [.. Encoding.UTF8.GetBytes($"data: {First}\n\ndata: {{\"choices\":[{{\"delta\":{{\"content\":\""),
            0xf0, 0x9f, .. "\"}}]}\n\ndata: [DONE]\n\n"u8];
        var session = await Translate(bytes, size);
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal("开头", session.Text);
        Assert.IsType<TranslationFailedException>(session.Failure);
        Assert.Contains("完整", session.Error);
    }

    [Theory]
    [InlineData(Reasoning)]
    [InlineData(Stop)]
    [InlineData("""{"choices":[{"delta":{"content":"Translation: "}}]}""")]
    [InlineData("""{"choices":[{"delta":{"content":"译文：\u200b"}}]}""")]
    [InlineData("""{"choices":[{"delta":{"content":" \n\u200b"}}]}""")]
    [InlineData("""{"choices":[{"delta":{"content":null}}]}""")]
    public async Task An_end_marker_without_readable_output_is_not_a_translation(string frame)
    {
        var session = await Translate(Encoding.UTF8.GetBytes($"data: {frame}\n\ndata: [DONE]\n\n"));
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Contains("正文", session.Error);
        Assert.DoesNotContain("private", session.Text);
    }

    [Fact]
    public async Task No_byte_prefix_before_the_full_sentinel_can_complete_a_translation()
    {
        var body = Encoding.UTF8.GetBytes($"data: {First}\r\n\r\ndata: [DONE]");
        for (int cut = 0; cut <= body.Length; cut++)
        {
            var session = await Translate(body[..cut], 1 + cut % 7);
            Assert.Equal(cut == body.Length ? TranslationState.Finished : TranslationState.Failed, session.State);
            Assert.Equal(cut < Encoding.UTF8.GetByteCount("data: " + First) ? "" : "开头", session.Text);
        }
    }

    [Fact]
    public async Task Text_after_a_stop_is_not_a_continuation_of_the_finished_choice()
    {
        var body = $"data: {First}\n\ndata: {Stop}\n\ndata: {First}\n\ndata: [DONE]\n\n";
        var session = await Translate(Encoding.UTF8.GetBytes(body));
        Assert.Equal(TranslationState.Failed, session.State);
        Assert.Equal("开头", session.Text);
    }

    [Fact]
    public async Task Cancellation_wins_over_an_already_buffered_invalid_tail()
    {
        using var cancel = new CancellationTokenSource();
        var body = $"data: {First}\n\ndata: {{bad\n\ndata: [DONE]\n\n";
        var session = await Translate(Encoding.UTF8.GetBytes(body), stopOnText: cancel);
        Assert.Equal(TranslationState.Cancelled, session.State);
        Assert.Equal("开头", session.Text);
        Assert.Null(session.Failure);
    }
}
