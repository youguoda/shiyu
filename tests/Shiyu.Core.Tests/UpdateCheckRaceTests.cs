using System.Diagnostics;
using System.Net;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 更新检查的并行竞速（10WH）：API 与各清单候选（直连 + 镜像）同时出发，共用
/// 一个总预算，第一个有效清单胜出并取消其余。这里用可控的假处理器钉住时间、
/// 取消与状态字段语义——不联网；测试注入毫秒级预算，真实 15 秒预算下的前后
/// 数字由独立基准复测。
/// </summary>
public class UpdateCheckRaceTests
{
    private static readonly UpdateChannel Channel = new("example", "shiyu", "shiyu-win-x64.zip");
    private static readonly string ApiUrl = Channel.LatestUrl;
    private static readonly string DirectUrl = Channel.LatestManifestUrl;

    /// <summary>API 一路 + 直连清单一路 + 3 个镜像清单：共 5 路，修复前后请求总数不变。</summary>
    private static readonly int ExpectedRequests = 1 + UpdateOrchestrator.CandidateUrls(DirectUrl).Count;

    private const string ReleaseJson = """
        {
          "tag_name": "v9.9.9",
          "body": "说明",
          "published_at": "2026-10-22T03:00:00Z",
          "assets": [
            { "name": "shiyu-win-x64.zip", "size": 10, "browser_download_url": "https://example.invalid/shiyu-win-x64.zip" },
            { "name": "shiyu-win-x64.zip.sig", "size": 72, "browser_download_url": "https://example.invalid/shiyu-win-x64.zip.sig" }
          ]
        }
        """;

    [Fact]
    public void The_single_check_budget_matches_the_old_per_road_budget()
    {
        // 单一总预算与修复前每一路的预算一致：最坏从 5 × 15s 收成 1 × 15s。
        Assert.Equal(TimeSpan.FromSeconds(15), UpdateOrchestrator.DefaultCheckBudget);
    }

    /// <summary>
    /// 报告里的 30.08s 场景（API 挂 + 直连挂 + 镜像1 404 + 镜像2 可用）：旧实现
    /// 要烧完 API 与直连两轮超时才轮到镜像2；现在五路同时出发，镜像2 一到就赢。
    /// </summary>
    [Fact]
    public async Task A_working_mirror_wins_immediately_while_the_api_and_direct_manifest_hang()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Hang(DirectUrl)
            .Status(Mirror(0), HttpStatusCode.NotFound)
            .Ok(Mirror(1), ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(5) };

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((0, 200), (check.ApiStatus, check.ManifestStatus));
        // 并行竞速下是毫秒级；旧的串行实现（API 5s 超时 + 直连 5s 超时）要 ≥10s。
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"working mirror waited {watch.Elapsed.TotalSeconds:F2}s behind hanging candidates");
        Assert.Equal(ExpectedRequests, handler.Requests);
        Assert.True(
            handler.MaxActive >= 2,
            $"hanging API and direct manifest should be in flight together (max={handler.MaxActive})");
        // 输掉的两路在途请求（API、直连）都被取消，不留悬挂连接。
        await WaitUntil(
            () => handler.Cancelled == 2,
            $"losing in-flight requests should be cancelled (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 报告里的 75.02s 场景：所有候选都不回应。总预算一到就收场，只发一轮请求
    /// （1 API + 4 清单候选），不重试、不轮询。
    /// </summary>
    [Fact]
    public async Task When_every_candidate_hangs_the_whole_check_stops_at_the_single_budget()
    {
        const int budgetMs = 500;
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromMilliseconds(budgetMs) };

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.Null(check.Release);
        Assert.Equal((0, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("连不上 GitHub，检查网络后再试。", check.Problem);
        Assert.Equal(ExpectedRequests, handler.Requests);
        // 五路同时出发：旧的串行实现峰值只有 1，且要 5 × budget 才收场。
        Assert.Equal(ExpectedRequests, handler.MaxActive);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(budgetMs / 2),
            $"returned before the budget could have elapsed ({watch.Elapsed.TotalMilliseconds:F0}ms)");
        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(2000),
            $"single budget of {budgetMs}ms took {watch.Elapsed.TotalSeconds:F2}s (sequential would be 5x)");
        await WaitUntil(
            () => handler.Cancelled == ExpectedRequests,
            $"every request should be cancelled at budget expiry (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 兜底死线：即使某个自定义处理器完全不理会取消令牌，总预算到点也必须收场，
    /// 不能把调用方永远吊在半空。
    /// </summary>
    [Fact]
    public async Task A_handler_that_ignores_cancellation_cannot_stretch_the_budget()
    {
        using var handler = new ScriptedRaceHandler().IgnoreCancellation().HangEverything();
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromMilliseconds(150) };

        UpdateCheck check;
        var watch = Stopwatch.StartNew();
        try
        {
            check = await Within(orchestrator.CheckAsync());
        }
        finally
        {
            watch.Stop();
            handler.Release();
        }

        Assert.Null(check.Release);
        Assert.Equal((0, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(ExpectedRequests, handler.Requests);
        Assert.Equal(ExpectedRequests, handler.MaxActive);
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"token-ignoring handler stretched the check to {watch.Elapsed.TotalSeconds:F2}s");
        await WaitUntil(() => handler.Completed == ExpectedRequests, "released requests should finish");
    }

    /// <summary>
    /// 先回来的结果畸形（API 与直连都 200 但解析不出发布），不能就此收手：稍后
    /// 镜像上的有效清单仍要被接受，API/清单各自的状态照实记。
    /// </summary>
    [Fact]
    public async Task Malformed_results_do_not_stop_a_later_valid_manifest()
    {
        using var handler = new ScriptedRaceHandler()
            .Ok(ApiUrl, """{"tag_name":123}""")
            .Ok(DirectUrl, "[]")
            .Status(Mirror(0), HttpStatusCode.NotFound)
            .Ok(Mirror(1), ReleaseJson, delay: TimeSpan.FromMilliseconds(120));
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(5) };

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((200, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(ExpectedRequests, handler.Requests);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(80),
            "the valid manifest was intentionally delayed; returning earlier means it did not win");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"check took {watch.Elapsed.TotalSeconds:F2}s");
    }

    /// <summary>
    /// API 率限流（403 + X-RateLimit-Reset）已返回、清单随后胜出：API 状态照实
    /// 记 403，不因赢家是清单而抹掉；有发布时 LimitedUntil 不再是失败原因。
    /// </summary>
    [Fact]
    public async Task A_rate_limited_api_status_is_kept_when_the_manifest_wins_the_race()
    {
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(1_792_642_518);
        using var handler = new ScriptedRaceHandler()
            .RateLimited(ApiUrl, resetAt)
            // 让镜像稍后一点回来，确定是 API 的 403 先落地、清单随后胜出。
            .Ok(Mirror(0), ReleaseJson, delay: TimeSpan.FromMilliseconds(60));
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(5) };

        var check = await orchestrator.CheckAsync();

        Assert.NotNull(check.Release);
        Assert.Equal((403, 200), (check.ApiStatus, check.ManifestStatus));
    }

    /// <summary>
    /// 全部失败时保留现有状态语义：API 限流回执仍要带出来，清单状态取最后一路
    /// 候选（镜像顺序的末尾）的状态，和旧串行的「最后一个 manifestStatus」一致。
    /// </summary>
    [Fact]
    public async Task All_failed_still_reports_rate_limit_and_the_last_manifest_status()
    {
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(1_792_642_518);
        using var handler = new ScriptedRaceHandler()
            .RateLimited(ApiUrl, resetAt)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.ServiceUnavailable)
            .Status(Mirror(1), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(5) };

        var check = await orchestrator.CheckAsync();

        Assert.Null(check.Release);
        Assert.Equal((403, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(resetAt, check.LimitedUntil);
        Assert.Contains($"约 {resetAt.ToLocalTime():HH:mm} 恢复", check.Problem);
        Assert.Equal(1, check.LogFields.Single(field => field.Key == "limited").Number);
        Assert.Equal(ExpectedRequests, handler.Requests);
    }

    /// <summary>
    /// API 与清单都不回应、只有最后一个镜像 404：清单状态取最后一路（404），
    /// API 状态 0——与旧串行「API 超时、最后一个候选 404」的字段一致。
    /// </summary>
    [Fact]
    public async Task A_hanging_api_with_all_manifest_404s_keeps_the_last_manifest_status()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.NotFound)
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Status(Mirror(2), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromMilliseconds(300) };

        var check = await orchestrator.CheckAsync();

        Assert.Null(check.Release);
        Assert.Equal((0, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("暂时拿不到发布信息，稍后再试。", check.Problem);
    }

    [Fact]
    public async Task Cancelling_before_the_check_starts_throws_without_sending_any_request()
    {
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new UpdateOrchestrator(http, Path.GetTempPath(), Channel).CheckAsync(cancelled.Token));

        Assert.Equal(0, handler.Requests);
    }

    /// <summary>
    /// 调用方取消仍是「抛 OperationCanceledException」，不能被竞速里每一路的
    /// 「没有回应」吞成「连不上 GitHub」；每个在途请求都要收到取消。
    /// </summary>
    [Fact]
    public async Task Cancelling_a_hung_check_throws_promptly_and_cancels_every_request()
    {
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        using var cancelled = new CancellationTokenSource();
        var check = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(10) }
            .CheckAsync(cancelled.Token);

        await WaitUntil(() => handler.Requests == ExpectedRequests, "all candidates should start together");
        var watch = Stopwatch.StartNew();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(3)));
        watch.Stop();

        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"caller cancellation took {watch.Elapsed.TotalSeconds:F2}s");
        await WaitUntil(
            () => handler.Cancelled == ExpectedRequests,
            $"every in-flight request should be cancelled (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 多个有效结果同时可用（例如 API 与镜像都通）：只返回一个发布，其余取消，
    /// 不因迟到的那一路而抛异常。
    /// </summary>
    [Fact]
    public async Task Only_one_release_is_returned_when_several_candidates_answer()
    {
        using var handler = new ScriptedRaceHandler()
            .Ok(ApiUrl, ReleaseJson)
            .Ok(DirectUrl, ReleaseJson)
            .Ok(Mirror(0), ReleaseJson)
            .Ok(Mirror(1), ReleaseJson)
            .Ok(Mirror(2), ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = new UpdateOrchestrator(http, Path.GetTempPath(), Channel) { CheckBudget = TimeSpan.FromSeconds(5) };

        var check = await Within(orchestrator.CheckAsync());

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal(ExpectedRequests, handler.Requests);
    }

    private static string Mirror(int index) => UpdateOrchestrator.DownloadMirrorPrefixes[index] + DirectUrl;

    /// <summary>测试自身的保护带：被测代码若挂死，测试在几秒内失败而不是拖住整套测试。</summary>
    private static async Task<UpdateCheck> Within(Task<UpdateCheck> check)
    {
        try
        {
            return await check.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException("CheckAsync did not finish within the test guard band.");
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), because);
            await Task.Delay(10);
        }
    }

    private enum Behaviour
    {
        Hang,
        Ok,
        Status,
        RateLimited,
    }

    private sealed record Scripted(
        Behaviour Kind,
        string? Body = null,
        HttpStatusCode Status = HttpStatusCode.OK,
        TimeSpan? Delay = null,
        DateTimeOffset? ResetAt = null);

    /// <summary>
    /// 按完整 URL 编排的假处理器：可以挂起、延迟、回指定状态/正文或限流回执；
    /// 统计发出、完成、被取消的请求数。不在表里的 URL 一律 404。
    /// </summary>
    private sealed class ScriptedRaceHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Scripted> _responses = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;
        private int _completed;
        private int _cancelled;
        private int _active;
        private int _maxActive;
        private bool _ignoreCancellation;

        public int Requests => Volatile.Read(ref _requests);
        public int Completed => Volatile.Read(ref _completed);
        public int Cancelled => Volatile.Read(ref _cancelled);
        public int MaxActive => Volatile.Read(ref _maxActive);

        public ScriptedRaceHandler HangEverything()
        {
            foreach (var url in UpdateOrchestrator.CandidateUrls(DirectUrl))
            {
                _responses[url] = new Scripted(Behaviour.Hang);
            }

            _responses[ApiUrl] = new Scripted(Behaviour.Hang);
            return this;
        }

        public ScriptedRaceHandler Hang(string url) => Set(url, new Scripted(Behaviour.Hang));

        public ScriptedRaceHandler Ok(string url, string body, TimeSpan? delay = null)
            => Set(url, new Scripted(Behaviour.Ok, body, Delay: delay));

        public ScriptedRaceHandler Status(string url, HttpStatusCode status)
            => Set(url, new Scripted(Behaviour.Status, Status: status));

        public ScriptedRaceHandler RateLimited(string url, DateTimeOffset resetAt)
            => Set(url, new Scripted(Behaviour.RateLimited, ResetAt: resetAt));

        public ScriptedRaceHandler IgnoreCancellation()
        {
            _ignoreCancellation = true;
            return this;
        }

        public void Release() => _release.TrySetResult();

        private ScriptedRaceHandler Set(string url, Scripted response)
        {
            _responses[url] = response;
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref _requests);
            var active = Interlocked.Increment(ref _active);
            UpdateMax(active);
            var url = request.RequestUri!.ToString();
            var scripted = _responses.TryGetValue(url, out var found)
                ? found
                : new Scripted(Behaviour.Status, Status: HttpStatusCode.NotFound);
            var token = _ignoreCancellation ? CancellationToken.None : cancellation;

            try
            {
                if (scripted.Delay is { } delay)
                {
                    await Task.Delay(delay, token);
                }

                if (scripted.Kind == Behaviour.Hang)
                {
                    await _release.Task.WaitAsync(token);
                    Interlocked.Increment(ref _completed);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(ReleaseJson),
                    };
                }

                var message = scripted.Kind switch
                {
                    Behaviour.Ok => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(scripted.Body ?? string.Empty),
                    },
                    Behaviour.RateLimited => RateLimitedResponse(scripted.ResetAt!.Value),
                    _ => new HttpResponseMessage(scripted.Status),
                };
                Interlocked.Increment(ref _completed);
                return message;
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private void UpdateMax(int active)
        {
            int seen;
            while (active > (seen = Volatile.Read(ref _maxActive)))
            {
                if (Interlocked.CompareExchange(ref _maxActive, active, seen) == seen)
                {
                    return;
                }
            }
        }

        private static HttpResponseMessage RateLimitedResponse(DateTimeOffset resetAt)
        {
            var message = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"API rate limit exceeded"}"""),
            };
            message.Headers.Add("X-RateLimit-Remaining", "0");
            message.Headers.Add("X-RateLimit-Reset", resetAt.ToUnixTimeSeconds().ToString());
            return message;
        }
    }
}
