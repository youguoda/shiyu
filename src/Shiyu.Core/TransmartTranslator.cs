using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shiyu.Core;

/// <summary>
/// 腾讯交互翻译（TranSmart）网页接口的整段翻译器（票 41）。POST
/// <c>https://transmart.qq.com/api/imt</c>，JSON 体：
/// <c>{header:{fn:"auto_translation", client_key}, type:"plain", model_category:"normal",
/// source:{lang, text_list}, target:{lang}}</c>。
///
/// 按行切分：<c>text_list</c> 是逐行的数组，返回的 <c>auto_translation[]</c> 用 <c>\n</c> 拼回。
/// 2026-10-04 的探针直连实测给出两条结论，这里照它们实现：
/// <list type="bullet">
/// <item><b>空行</b>：text_list 里的空串原位返回、数组长度不变——空行直接发，
/// 不必本地剔除再回填。</item>
/// <item><b>源语言</b>：<c>source.lang</c> 接受 <c>"auto"</c>。用户没指定源语言就发 auto，
/// 所以没有"按文字系统推断源语言"那一支，也就没有"拉丁文字一律当英文"的已知局限。</item>
/// </list>
/// 这两条若哪天变了，探针会先红（见 tools/probes/probe-free-engines.ps1）。
/// </summary>
internal sealed class TransmartTranslator(HttpClient http) : IWholeTextTranslator
{
    private const string Endpoint = "https://transmart.qq.com/api/imt";

    /// <summary>每个进程生成一次：<c>browser-chrome-130.0.0-Windows_10-{8 位随机}-{毫秒时间戳}</c>。</summary>
    internal static string ClientKey { get; } = MakeClientKey();

    // 这里只知道在哪一步被打断。是否用户取消，由持有两个令牌的后端区分。
    internal sealed class Interrupted(bool headersReceived, CancellationToken token) : OperationCanceledException(token)
    {
        internal string Stage { get; } = headersReceived ? "读取响应体" : "尚未收到响应头";
    }

    public async Task<string> TranslateAsync(
        string text, FreeEngineLanguage? from, FreeEngineLanguage to, CancellationToken cancellation)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');

        var body = new JsonObject
        {
            ["header"] = new JsonObject { ["fn"] = "auto_translation", ["client_key"] = ClientKey },
            ["type"] = "plain",
            ["model_category"] = "normal",
            ["source"] = new JsonObject { ["lang"] = from?.Tencent ?? "auto", ["text_list"] = JsonSerializer.SerializeToNode(lines) },
            ["target"] = new JsonObject { ["lang"] = to.Tencent },
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        // 伪造的 UA/Referer 只在这条请求上，不进共享客户端的默认头。
        message.Headers.UserAgent.ParseAdd(WebEngineHeaders.ChromeUserAgent);
        message.Headers.Referrer = new Uri("https://transmart.qq.com/");

        var headersReceived = false;
        try
        {
            // 响应头与正文共用单块预算。已经知道是 429 等错误时，不再等错误页的正文。
            using var response = await AwaitStage(
                http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation), cancellation);
            headersReceived = true;
            if (!response.IsSuccessStatusCode)
            {
                throw new FreeEngineException($"腾讯返回 HTTP {(int)response.StatusCode}")
                {
                    Issue = response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable
                        ? FreeEngineIssue.Busy : FreeEngineIssue.Refused,
                    RetryAfter = response.Headers.RetryAfter,
                };
            }

            return Interpret(await AwaitStage(response.Content.ReadAsStringAsync(cancellation), cancellation), lines);
        }
        catch (OperationCanceledException)
        {
            throw new Interrupted(headersReceived, cancellation);
        }
    }

    // Some handlers finish only after cancellation. Bound the caller's wait
    // separately, and still dispose any late response and observe faults.
    private static async Task<T> AwaitStage<T>(Task<T> pending, CancellationToken token)
    {
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveLate(pending);
            throw;
        }

        static async Task ObserveLate(Task<T> task)
        {
            try
            {
                if (await task.ConfigureAwait(false) is HttpResponseMessage late) late.Dispose();
            }
            catch (Exception)
            {
                // expected: the owner already stopped or reported the deadline.
            }
        }
    }

    // A failed or incomplete block must never be copied or logged as a
    // finished translation. Keep earlier complete blocks in TranslationSession.
    private static string Interpret(string body, string[] source)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("header", out var header) && header.TryGetProperty("ret_code", out var code))
            {
                if (code.ValueKind == JsonValueKind.String && code.ValueEquals("busy"))
                    throw new FreeEngineException("腾讯服务繁忙") { Issue = FreeEngineIssue.Busy };
                if (code.ValueKind != JsonValueKind.String || !code.ValueEquals("succ"))
                    throw new FreeEngineException("腾讯未接受本次翻译") { Issue = FreeEngineIssue.Refused };
            }
            if (!root.TryGetProperty("auto_translation", out var list) || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() != source.Length)
                throw new FreeEngineException("腾讯返回的译文行数不符") { Issue = FreeEngineIssue.Incomplete };

            var result = new string[source.Length];
            for (var i = 0; i < source.Length; i++)
            {
                var item = list[i];
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } line
                    || string.IsNullOrWhiteSpace(line) != string.IsNullOrWhiteSpace(source[i]))
                    throw new FreeEngineException("腾讯返回的译文与原文行不匹配") { Issue = FreeEngineIssue.Incomplete };
                result[i] = line;
            }
            return string.Join('\n', result);
        }
        catch (Exception failure) when (failure is JsonException or InvalidOperationException)
        {
            // expected: do not include a fragment of an unexpected response in diagnostics.
            throw new FreeEngineException("腾讯的应答格式不正确") { Issue = FreeEngineIssue.Incomplete };
        }
    }

    private static string MakeClientKey()
    {
        const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var random = string.Create(8, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Alphabet[Random.Shared.Next(Alphabet.Length)];
            }
        });

        return $"browser-chrome-130.0.0-Windows_10-{random}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }
}
