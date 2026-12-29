using System.Diagnostics;
using System.Net;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 更新检查的错峰竞速（10WH）：先单独问 API（首选），API 迟迟不答或失败再启用直连
/// latest.json，直连也迟迟不答或失败再并行启用 3 个镜像；全程共用一个总预算，第一个
/// 有效清单胜出并取消其余。这里用可控的假处理器钉住每一波的请求数、时间与取消/状态
/// 字段语义——不联网；测试注入毫秒级预算与 hedge 提前量，真实 15 秒预算下的前后
/// 数字由独立基准复测。
/// </summary>
public class UpdateCheckRaceTests
{
    private static readonly UpdateChannel Channel = new("example", "shiyu", "shiyu-win-x64.zip");
    private static readonly string ApiUrl = Channel.LatestUrl;
    private static readonly string DirectUrl = Channel.LatestManifestUrl;

    /// <summary>API 一路 + 直连清单一 + 镜像清单三路：全部用上时共 5 路（与旧串行最坏相同）。</summary>
    private static readonly int AllRequests = 1 + UpdateOrchestrator.CandidateUrls(DirectUrl).Count;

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
    public void The_single_budget_and_hedge_defaults_match_production()
    {
        // 单一总预算与修复前每一路的预算一致：最坏从 5 × 15s 收成 1 × 15s。
        Assert.Equal(TimeSpan.FromSeconds(15), UpdateOrchestrator.DefaultCheckBudget);
        // 400ms 提前量：正常网络（API 暖连接百毫秒级）不触发额外请求；镜像兜底仍 <1s。
        Assert.Equal(TimeSpan.FromMilliseconds(400), UpdateOrchestrator.DefaultApiHedge);
        Assert.Equal(TimeSpan.FromMilliseconds(400), UpdateOrchestrator.DefaultDirectHedge);
    }

    /// <summary>正常网络：API 可用且响应够快时只发 1 个请求，直连与镜像一概不发。</summary>
    [Fact]
    public async Task A_healthy_api_costs_a_single_request_and_no_hedge_fires()
    {
        using var handler = new ScriptedRaceHandler()
            .Ok(ApiUrl, ReleaseJson, delay: TimeSpan.FromMilliseconds(30))
            .Ok(DirectUrl, ReleaseJson)
            .OkIfAsked(Mirror(0), ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 300, directHedgeMs: 300);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((200, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(1, handler.Requests);
        Assert.Equal([ApiUrl], handler.StartedUrls);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"healthy check took {watch.Elapsed.TotalSeconds:F2}s");
    }

    /// <summary>API 在 hedge 提前量内答复时也不会多打直连清单。</summary>
    [Fact]
    public async Task An_api_that_answers_within_the_hedge_costs_no_extra_request()
    {
        using var handler = new ScriptedRaceHandler()
            .Ok(ApiUrl, ReleaseJson, delay: TimeSpan.FromMilliseconds(120))
            .Ok(DirectUrl, ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 400, directHedgeMs: 400);

        var check = await Within(orchestrator.CheckAsync());

        Assert.NotNull(check.Release);
        Assert.Equal((200, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(1, handler.Requests);
        Assert.Equal([ApiUrl], handler.StartedUrls);
    }

    /// <summary>
    /// API 慢于 hedge 提前量、直连清单又 404：镜像被提前启用，但 API 随后带着有效
    /// 发布到达时仍以 API 为准（与旧串行「API 先问」一致），manifest 记 0。
    /// </summary>
    [Fact]
    public async Task An_api_that_answers_after_the_hedge_still_beats_a_slower_mirror()
    {
        using var handler = new ScriptedRaceHandler()
            .Ok(ApiUrl, ReleaseJson, delay: TimeSpan.FromMilliseconds(160))
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Ok(Mirror(0), ReleaseJson, delay: TimeSpan.FromMilliseconds(200));
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal((200, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(AllRequests, handler.Requests);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(140),
            $"API was delayed on purpose; returned at {watch.Elapsed.TotalMilliseconds:F0}ms, so it did not win");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"check took {watch.Elapsed.TotalSeconds:F2}s");
    }

    /// <summary>
    /// API 403 限流（带 X-RateLimit-Reset）快速失败后直连清单可用：只发 2 个请求，
    /// API 状态照实记 403，清单 200；有发布时不再把限流当作失败原因。
    /// </summary>
    [Fact]
    public async Task A_failed_api_falls_back_to_the_direct_manifest_in_two_requests()
    {
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(1_792_642_518);
        using var handler = new ScriptedRaceHandler()
            .RateLimited(ApiUrl, resetAt)
            .Ok(DirectUrl, ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 400, directHedgeMs: 400);

        var check = await Within(orchestrator.CheckAsync());

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((403, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Null(check.LimitedUntil);
        Assert.Equal(2, handler.Requests);
        Assert.Equal([ApiUrl, DirectUrl], handler.StartedUrls);
    }

    /// <summary>
    /// API 挂起、直连清单可用：API 的 hedge 提前量一到就启用直连并胜出，只发 2 个
    /// 请求（旧串行要等 API 满 15 秒才会走到直连）。
    /// </summary>
    [Fact]
    public async Task A_hanging_api_reaches_a_working_direct_manifest_with_only_two_requests()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Ok(DirectUrl, ReleaseJson, delay: TimeSpan.FromMilliseconds(30));
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 100, directHedgeMs: 100, budgetMs: 5000);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal((0, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(2, handler.Requests);
        Assert.Equal([ApiUrl, DirectUrl], handler.StartedUrls);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(90),
            $"direct manifest should start after the API hedge ({watch.Elapsed.TotalMilliseconds:F0}ms)");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"check took {watch.Elapsed.TotalSeconds:F2}s");
        await WaitUntil(() => handler.Cancelled == 1, $"hanging API should be cancelled (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 报告里的 30.08s 场景（API 挂 + 直连挂 + 镜像1 404 + 镜像2 可用）：旧串行要
    /// 烧完 API、直连两轮 15s 超时才轮到镜像 2；现在两段 hedge 后并行启用镜像，
    /// 镜像 2 一到就赢并取消仍在挂起的 API 与直连。测试用 150ms hedge 压缩时序，
    /// 生产默认 400ms 时同一场景约 0.8s（独立基准实测）。
    /// </summary>
    [Fact]
    public async Task Hanging_api_and_direct_manifest_reach_a_working_mirror_in_under_a_second()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Hang(DirectUrl)
            .Status(Mirror(0), HttpStatusCode.NotFound)
            .Ok(Mirror(1), ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 150, directHedgeMs: 150, budgetMs: 5000);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((0, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(AllRequests, handler.Requests);
        Assert.Equal(
            [ApiUrl, DirectUrl, Mirror(0), Mirror(1), Mirror(2)],
            handler.StartedUrls);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(250),
            $"mirrors should start only after both hedges ({watch.Elapsed.TotalMilliseconds:F0}ms)");
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(1),
            $"working mirror took {watch.Elapsed.TotalSeconds:F2}s after the hedges");
        // 镜像 2 胜出时，挂起的 API 与直连都已被取消；镜像 1 的 404 与镜像 3 的 404 已自然完成。
        await WaitUntil(() => handler.Cancelled == 2, $"hanging API and direct manifest should be cancelled (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 报告里的 75.02s 场景：所有候选都不回应。总预算一到就收场，只发一轮请求
    /// （1 API + 1 直连 + 3 镜像 = 5 路），不重试、不轮询。
    /// </summary>
    [Fact]
    public async Task When_every_candidate_hangs_the_whole_check_stops_at_the_single_budget()
    {
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 600);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.Null(check.Release);
        Assert.Equal((0, 0), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("连不上 GitHub，检查网络后再试。", check.Problem);
        Assert.Equal(AllRequests, handler.Requests);
        Assert.Equal(AllRequests, handler.MaxActive);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(450),
            $"returned before the budget could have elapsed ({watch.Elapsed.TotalMilliseconds:F0}ms)");
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"single budget of 600ms took {watch.Elapsed.TotalSeconds:F2}s (old serial would be 5 × 15s)");
        await WaitUntil(
            () => handler.Cancelled == AllRequests,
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
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 500);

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
        Assert.Equal(AllRequests, handler.Requests);
        Assert.Equal(AllRequests, handler.MaxActive);
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"token-ignoring handler stretched the check to {watch.Elapsed.TotalSeconds:F2}s");
        await WaitUntil(() => handler.Completed == AllRequests, "released requests should finish");
    }

    /// <summary>
    /// 明确失败（非超时）快速走完三波：不等 hedge 提前量，也不会因为 API 500 / 直连
    /// 404 就漏掉后面的镜像；请求顺序固定为 API → 直连 → 3 个镜像。
    /// </summary>
    [Fact]
    public async Task Fast_failures_walk_all_waves_without_waiting_for_hedges()
    {
        using var handler = new ScriptedRaceHandler()
            .Status(ApiUrl, HttpStatusCode.InternalServerError)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.ServiceUnavailable)
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Status(Mirror(2), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 5000, directHedgeMs: 5000, budgetMs: 10000);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.Null(check.Release);
        Assert.Equal((500, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("暂时拿不到发布信息，稍后再试。", check.Problem);
        Assert.Equal(AllRequests, handler.Requests);
        Assert.Equal(
            [ApiUrl, DirectUrl, Mirror(0), Mirror(1), Mirror(2)],
            handler.StartedUrls);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"fast failures took {watch.Elapsed.TotalSeconds:F2}s");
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
        var orchestrator = Orchestrator(http, apiHedgeMs: 1000, directHedgeMs: 1000, budgetMs: 5000);

        var watch = Stopwatch.StartNew();
        var check = await Within(orchestrator.CheckAsync());
        watch.Stop();

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((200, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(AllRequests, handler.Requests);
        Assert.True(
            watch.Elapsed >= TimeSpan.FromMilliseconds(80),
            "the valid manifest was intentionally delayed; returning earlier means it did not win");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"check took {watch.Elapsed.TotalSeconds:F2}s");
    }

    /// <summary>
    /// 挂起路超时的「没有回应」（0）不得覆盖已拿到的明确状态：直连 404、镜像 1 503、
    /// 镜像 2 404、镜像 3 挂起到总预算——清单状态取候选顺序最后一个有回应的 404。
    /// </summary>
    [Fact]
    public async Task A_hanging_mirror_does_not_overwrite_an_answered_manifest_status()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.ServiceUnavailable)
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Hang(Mirror(2));
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 350);

        var check = await Within(orchestrator.CheckAsync());

        Assert.Null(check.Release);
        Assert.Equal((0, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("暂时拿不到发布信息，稍后再试。", check.Problem);
    }

    /// <summary>
    /// 镜像全部挂起时，直连唯一给出的 503 也必须保留（不能变成 0）；API 挂起仍记 0。
    /// </summary>
    [Fact]
    public async Task A_direct_manifest_answer_survives_all_mirrors_hanging()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Status(DirectUrl, HttpStatusCode.ServiceUnavailable)
            .Hang(Mirror(0))
            .Hang(Mirror(1))
            .Hang(Mirror(2));
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 350);

        var check = await Within(orchestrator.CheckAsync());

        Assert.Null(check.Release);
        Assert.Equal((0, 503), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("暂时拿不到发布信息，稍后再试。", check.Problem);
    }

    /// <summary>
    /// API 与全部清单都不回应：清单状态 0，Problem 仍是「连不上 GitHub」。
    /// </summary>
    [Fact]
    public async Task A_hanging_api_with_all_manifest_404s_keeps_the_manifest_status()
    {
        using var handler = new ScriptedRaceHandler()
            .Hang(ApiUrl)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.NotFound)
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Status(Mirror(2), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 300);

        var check = await Within(orchestrator.CheckAsync());

        Assert.Null(check.Release);
        Assert.Equal((0, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal("暂时拿不到发布信息，稍后再试。", check.Problem);
    }

    /// <summary>
    /// 全部失败时保留现有状态语义：API 限流回执仍要带出来，清单状态取候选顺序里
    /// 最后一个有回应的状态（镜像 3 的 404），和旧串行最后一路一致。
    /// </summary>
    [Fact]
    public async Task All_failed_still_reports_rate_limit_and_the_last_manifest_status()
    {
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(1_792_642_518);
        using var handler = new ScriptedRaceHandler()
            .RateLimited(ApiUrl, resetAt)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Status(Mirror(0), HttpStatusCode.ServiceUnavailable)
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Status(Mirror(2), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 1000, directHedgeMs: 1000, budgetMs: 5000);

        var check = await Within(orchestrator.CheckAsync());

        Assert.Null(check.Release);
        Assert.Equal((403, 404), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(resetAt, check.LimitedUntil);
        Assert.Contains($"约 {resetAt.ToLocalTime():HH:mm} 恢复", check.Problem);
        Assert.Equal(1, check.LogFields.Single(field => field.Key == "limited").Number);
        Assert.Equal(AllRequests, handler.Requests);
    }

    /// <summary>
    /// API 限流快速 403、直连 404、镜像 2 可用：照实记 api=403、manifest=200；有发布
    /// 时 LimitedUntil 不再是失败原因。
    /// </summary>
    [Fact]
    public async Task A_rate_limited_api_status_is_kept_when_a_mirror_wins()
    {
        var resetAt = DateTimeOffset.FromUnixTimeSeconds(1_792_642_518);
        using var handler = new ScriptedRaceHandler()
            .RateLimited(ApiUrl, resetAt)
            .Status(DirectUrl, HttpStatusCode.NotFound)
            .Ok(Mirror(0), ReleaseJson, delay: TimeSpan.FromMilliseconds(40))
            .Status(Mirror(1), HttpStatusCode.NotFound)
            .Status(Mirror(2), HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 1000, directHedgeMs: 1000, budgetMs: 5000);

        var check = await Within(orchestrator.CheckAsync());

        Assert.NotNull(check.Release);
        Assert.Equal((403, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Null(check.LimitedUntil);
    }

    [Fact]
    public async Task Cancelling_before_the_check_starts_throws_without_sending_any_request()
    {
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Orchestrator(http).CheckAsync(cancelled.Token));

        Assert.Equal(0, handler.Requests);
    }

    /// <summary>
    /// 调用方取消仍是「抛 OperationCanceledException」，不能被每一波的「没有回应」
    /// 吞成「连不上 GitHub」；每个在途请求都要收到取消。
    /// </summary>
    [Fact]
    public async Task Cancelling_a_hung_check_throws_promptly_and_cancels_in_flight_requests()
    {
        using var handler = new ScriptedRaceHandler().HangEverything();
        using var http = new HttpClient(handler);
        using var cancelled = new CancellationTokenSource();
        var orchestrator = Orchestrator(http, apiHedgeMs: 50, directHedgeMs: 50, budgetMs: 10000);
        var check = orchestrator.CheckAsync(cancelled.Token);

        await WaitUntil(() => handler.Requests == AllRequests, "all three waves should have started");
        var watch = Stopwatch.StartNew();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(3)));
        watch.Stop();

        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(2),
            $"caller cancellation took {watch.Elapsed.TotalSeconds:F2}s");
        await WaitUntil(
            () => handler.Cancelled == AllRequests,
            $"every in-flight request should be cancelled (cancelled={handler.Cancelled})");
    }

    /// <summary>
    /// 直连清单先给出有效发布：只发 API 与直连两个请求，镜像那一波根本不启动；
    /// 迟到/取消的那一路不抛异常、不重复返回结果。
    /// </summary>
    [Fact]
    public async Task Only_the_first_valid_manifest_wins_and_later_waves_are_not_started()
    {
        using var handler = new ScriptedRaceHandler()
            .Status(ApiUrl, HttpStatusCode.NotFound)
            .Ok(DirectUrl, ReleaseJson)
            .OkIfAsked(Mirror(0), ReleaseJson);
        using var http = new HttpClient(handler);
        var orchestrator = Orchestrator(http, apiHedgeMs: 300, directHedgeMs: 300, budgetMs: 5000);

        var check = await Within(orchestrator.CheckAsync());

        Assert.NotNull(check.Release);
        Assert.Equal(new UpdateVersion(9, 9, 9), check.Release.Version);
        Assert.Equal((404, 200), (check.ApiStatus, check.ManifestStatus));
        Assert.Equal(2, handler.Requests);
        Assert.Equal([ApiUrl, DirectUrl], handler.StartedUrls);
        Assert.DoesNotContain(handler.StartedUrls, url => url.StartsWith("https://gh-proxy.com/", StringComparison.Ordinal));
    }

    private static UpdateOrchestrator Orchestrator(
        HttpClient http, int apiHedgeMs = 400, int directHedgeMs = 400, int budgetMs = 5000)
        => new(http, Path.GetTempPath(), Channel)
        {
            CheckBudget = TimeSpan.FromMilliseconds(budgetMs),
            ApiHedge = TimeSpan.FromMilliseconds(apiHedgeMs),
            DirectHedge = TimeSpan.FromMilliseconds(directHedgeMs),
        };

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
    /// 按完整 URL 编排的假处理器：可以挂起、延迟、回指定状态/正文或限流回执；统计
    /// 发出顺序、并发峰值、完成数与被取消数。不在表里的 URL 一律 404；OkIfAsked 与
    /// Ok 相同，只是让「本不该被请求」的候选在误发时也能成功，便于断言请求数。
    /// </summary>
    private sealed class ScriptedRaceHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Scripted> _responses = new(StringComparer.Ordinal);
        private readonly List<string> _started = [];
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

        public IReadOnlyList<string> StartedUrls
        {
            get
            {
                lock (_started)
                {
                    return _started.ToArray();
                }
            }
        }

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

        public ScriptedRaceHandler OkIfAsked(string url, string body)
            => Set(url, new Scripted(Behaviour.Ok, body));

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
            var url = request.RequestUri!.ToString();
            Interlocked.Increment(ref _requests);
            lock (_started)
            {
                _started.Add(url);
            }

            var active = Interlocked.Increment(ref _active);
            UpdateMax(active);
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
