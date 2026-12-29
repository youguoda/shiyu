using System.Net.Http;

namespace Shiyu.Core;

/// <summary>
/// 更新的编排（票 09 / ADR-0010）：取清单 → 选资产 → 下载 → 下载 .sig 并
/// 验签 → 校验大小与 SHA-256（只管完整性，不再承担信任）→ 解压 → 写
/// pending。整个流程在 Core 里跑，HttpClient 与数据目录从外面注入，网络
/// 的每一个分叉都可以在测试里钉死。
///
/// 信任只有一道门：内置公钥对安装包完整字节的验签。没有 .sig 资产、
/// 签名下不来、验签不过——一律拒绝并清空暂存区，不存在任何"取不到就
/// 放行"的旁路；发布带了 .sha256 就必须下得来且对得上（从前的校验和
/// fail-open 已删）。
/// </summary>
public sealed class UpdateOrchestrator(
    HttpClient http,
    string dataDirectory,
    UpdateChannel? channel = null,
    string? publicKeyPem = null,
    string? userAgent = null)
{
    private readonly HttpClient _http = http;
    private readonly string _dataDirectory = dataDirectory;
    private readonly UpdateChannel _channel = channel ?? UpdateChannel.Default;
    private readonly string? _publicKeyPem = publicKeyPem;
    private readonly string _userAgent = userAgent ?? "Shiyu";

    /// <summary>
    /// 下载源：GitHub 直连打头，公共镜像垫后（直连实测 2026-10-19：gh-proxy 可用，
    /// mirror.ghproxy 与 ghfast.top 超时——镜像可用性会漂移，所以每个源都进链、
    /// 直连永远第一；漂了只是多花时间，不会失败）。镜像只做字节搬运：每一路的
    /// 字节都要过内置公钥验签与 SHA-256，被篡改的源一条也进不了安装。
    /// </summary>
    public static readonly string[] DownloadMirrorPrefixes =
    [
        "https://gh-proxy.com/",
        "https://mirror.ghproxy.com/",
        "https://ghfast.top/",
    ];

    /// <summary>下载候选：直连打头，镜像依次垫后。</summary>
    public static IReadOnlyList<string> CandidateUrls(string url)
    {
        var list = new List<string>(DownloadMirrorPrefixes.Length + 1) { url };
        list.AddRange(DownloadMirrorPrefixes.Select(prefix => prefix + url));
        return list;
    }

    /// <summary>
    /// GitHub refuses anonymous API calls without a User-Agent. On the shared
    /// process client the header cannot live on the client itself — it would
    /// claim every request Shiyu makes is an update check — so it rides on
    /// each message.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(
        string url, HttpCompletionOption completion, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(_userAgent);
        return await _http.SendAsync(request, completion, cancel);
    }

    /// <summary>
    /// 检查只取一个 KB 级清单：先问 API（首选）；API 迟迟不答或失败时提前启用直连
    /// 清单，直连也迟迟不答或失败时再并行启用镜像候选——全程共用一个总预算，先到
    /// 先得、赢家之外的请求立即取消。正常网络只发 1 个请求，API 挂时 2 个，只有
    /// API 与直连都不行才 fan-out 到 3 个镜像；最坏也只等这一个预算，别让窗口转
    /// 一分多钟。
    /// </summary>
    internal static readonly TimeSpan DefaultCheckBudget = TimeSpan.FromSeconds(15);

    /// <summary>API 发出后多久还没结果就提前启用直连清单（不必等满总预算）。</summary>
    internal static readonly TimeSpan DefaultApiHedge = TimeSpan.FromMilliseconds(400);

    /// <summary>直连清单发出后多久还没结果就并行启用 3 个镜像候选。</summary>
    internal static readonly TimeSpan DefaultDirectHedge = TimeSpan.FromMilliseconds(400);

    /// <summary>检查的总预算；测试注入毫秒级，生产沿用默认 15 秒。</summary>
    internal TimeSpan CheckBudget { get; init; } = DefaultCheckBudget;

    /// <summary>API 未答复时的提前量；测试注入毫秒级，生产沿用默认 400 毫秒。</summary>
    internal TimeSpan ApiHedge { get; init; } = DefaultApiHedge;

    /// <summary>直连清单未答复时的提前量；测试注入毫秒级，生产沿用默认 400 毫秒。</summary>
    internal TimeSpan DirectHedge { get; init; } = DefaultDirectHedge;

    private readonly record struct ManifestAttempt(
        ReleaseManifest? Release, int Status, DateTimeOffset? LimitedUntil);

    /// <summary>
    /// 最新发布：按候选顺序错峰竞速——0 = API（首选），1 = 直连 latest.json，2.. = 3 个
    /// 镜像 latest.json。API 单独一波，直连清单一波，镜像并行一波；每一波全部失败立即
    /// 进入下一波，未失败但过了 hedge 提前量也提前进入下一波。第一个有效清单胜出并
    /// 取消其余请求；全部失败时 API 状态与限流回执照实记，清单状态取候选顺序里最后
    /// 一个「有回应」的状态（挂起路超时的 0 不覆盖 404/503 等明确状态）。清单不签名
    /// 也无妨：信任只认安装包字节的验签，清单错了顶多装不上。
    /// </summary>
    public async Task<UpdateCheck> CheckAsync(CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();

        var apiUrl = _channel.LatestUrl;
        IReadOnlyList<string> manifestUrls = CandidateUrls(_channel.LatestManifestUrl);
#if DEBUG
        // Debug only: a release build takes its update source from nothing
        // but the compiled-in channel. 常量随读取一起住在 DEBUG 区（O-41）：
        // 无引用的私有常量也会留在元数据里，字面量进发布产物就没有干净的
        // 二进制验证可言。
        const string ApiOverrideVariable = "SHIYU_UPDATE_API";

        if (Environment.GetEnvironmentVariable(ApiOverrideVariable) is { Length: > 0 } overrideBase)
        {
            apiUrl = overrideBase.TrimEnd('/') + "/releases/latest";
            manifestUrls = [overrideBase.TrimEnd('/') + "/releases/latest/download/" + UpdateChannel.ManifestAssetName];
        }
#endif

        var urls = new string[1 + manifestUrls.Count];
        urls[0] = apiUrl;
        for (var i = 0; i < manifestUrls.Count; ++i)
        {
            urls[i + 1] = manifestUrls[i];
        }

        // 固定三波：API（1 路）→ 直连清单（1 路）→ 镜像清单（3 路并行）。每波最多 3 路
        // 并发（有界），只发这一轮、不重试不轮询；全部请求共用同一个总预算。
        (int First, int Count, TimeSpan Hedge)[] waves =
        [
            (0, 1, ApiHedge),
            (1, 1, DirectHedge),
            (2, urls.Length - 2, TimeSpan.Zero),
        ];

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(CheckBudget);
        var token = budget.Token;

        // 兜底死线：即使某个自定义 handler 不理会取消令牌，总预算一到也必须收场。
        var expiry = Task.Delay(Timeout.InfiniteTimeSpan, token);
        var slots = new Task<ManifestAttempt>?[urls.Length];
        var outcomes = new ManifestAttempt?[urls.Length];
        var running = new List<Task>();
        var all = new List<Task> { expiry };
        var wave = -1;
        Task? hedge = null;
        CancellationTokenSource? hedgeTimer = null;
        var waveRemaining = 0;

        void StartWave(int next)
        {
            hedgeTimer?.Cancel();
            hedgeTimer?.Dispose();
            hedgeTimer = null;
            wave = next;
            var (first, count, delay) = waves[wave];
            for (var i = first; i < first + count; ++i)
            {
                slots[i] = FetchManifestAsync(urls[i], token);
                running.Add(slots[i]!);
                all.Add(slots[i]!);
            }

            waveRemaining = count;
            if (delay > TimeSpan.Zero)
            {
                hedgeTimer = CancellationTokenSource.CreateLinkedTokenSource(token);
                hedge = Task.Delay(delay, hedgeTimer.Token);
            }
            else
            {
                hedge = null;
            }

            if (hedge is not null)
            {
                all.Add(hedge);
            }
        }

        try
        {
            StartWave(0);
            while (running.Count > 0)
            {
                var waits = new List<Task>(running.Count + 2);
                waits.AddRange(running);
                if (hedge is not null)
                {
                    waits.Add(hedge);
                }

                waits.Add(expiry);
                var finished = await Task.WhenAny(waits);
                if (ReferenceEquals(finished, expiry))
                {
                    break;
                }

                if (ReferenceEquals(finished, hedge))
                {
                    hedge = null;
                    hedgeTimer?.Dispose();
                    hedgeTimer = null;
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    if (wave + 1 < waves.Length)
                    {
                        StartWave(wave + 1);
                    }

                    continue;
                }

                var slot = Array.FindIndex(slots, candidate => ReferenceEquals(candidate, finished));
                running.Remove(finished);
                var attempt = await (Task<ManifestAttempt>)finished;
                cancel.ThrowIfCancellationRequested();
                outcomes[slot] = attempt;

                if (attempt.Release is not { } release)
                {
                    // 当前波次的候选全部失败：立即进入下一波，不用等 hedge 到点。
                    if (slot >= waves[wave].First && slot < waves[wave].First + waves[wave].Count)
                    {
                        waveRemaining--;
                        if (waveRemaining == 0 && wave + 1 < waves.Length)
                        {
                            hedge = null;
                            StartWave(wave + 1);
                        }
                    }

                    continue;
                }

                // 有效结果胜出：API 永远优先（与旧串行先问 API 一致）；清单胜出时
                // 若 API 已带着有效发布跑完，也以 API 为准（不让调度随机性改变结果
                // 来源）。API 若已跑完但没有发布（如 403 限流），照实记它的状态；
                // 还在路上则记 0（没有回应）。
                if (slot == 0)
                {
                    return new UpdateCheck(release, attempt.Status, 0, null);
                }

                if (outcomes[0] is { } apiDone && apiDone.Release is { } apiRelease)
                {
                    return new UpdateCheck(apiRelease, apiDone.Status, 0, null);
                }

                // API 若与赢家同一瞬跑完（WhenAny 先挑了清单），把它的结果也收进来：
                // 带有效发布则仍以 API 为准；只有状态（如 403）则照实记，不丢成 0。
                var apiAnswer = outcomes[0]
                    ?? (slots[0] is { IsCompletedSuccessfully: true } apiFinished ? apiFinished.Result : null);
                if (apiAnswer is { Release: { } apiReleaseAtTheSameTime })
                {
                    return new UpdateCheck(apiReleaseAtTheSameTime, apiAnswer.Value.Status, 0, null);
                }

                return new UpdateCheck(release, apiAnswer?.Status ?? 0, attempt.Status, null);
            }

            // 总预算到点（或所有候选都失败）：先收下与死线同时完成的候选；没跑完的
            // 按「没有回应」（状态 0）处理——与旧实现里那一路超时的结果一致。
            cancel.ThrowIfCancellationRequested();
            for (var i = 0; i < slots.Length; ++i)
            {
                if (outcomes[i] is null && slots[i] is { IsCompletedSuccessfully: true } done)
                {
                    outcomes[i] = done.Result;
                }
            }

            if (outcomes[0] is { } apiAtDeadline && apiAtDeadline.Release is { } apiReleaseAtDeadline)
            {
                return new UpdateCheck(apiReleaseAtDeadline, apiAtDeadline.Status, 0, null);
            }

            var winner = Array.FindIndex(outcomes, outcome => outcome is { } done && done.Release is not null);
            if (winner > 0)
            {
                var winning = outcomes[winner]!.Value;
                return new UpdateCheck(winning.Release, outcomes[0]?.Status ?? 0, winning.Status, null);
            }
        }
        finally
        {
            // 赢家返回或异常退出都要取消其余候选，并确认它们的异常被观察过。
            budget.Cancel();
            hedgeTimer?.Dispose();
            foreach (var task in all)
            {
                ObserveFault(task);
            }
        }

        cancel.ThrowIfCancellationRequested();

        // 全失败：API 状态与限流回执照实记；清单状态取候选顺序里最后一个「有回应」
        // （非 0）的状态——挂起路超时的 0 不得覆盖已经拿到的 404/503 等明确状态。
        var manifestStatus = 0;
        for (var i = 1; i < outcomes.Length; ++i)
        {
            if (outcomes[i] is { Status: not 0 } answered)
            {
                manifestStatus = answered.Status;
            }
        }

        return new UpdateCheck(null, outcomes[0]?.Status ?? 0, manifestStatus, outcomes[0]?.LimitedUntil);
    }

    private async Task<ManifestAttempt> FetchManifestAsync(string url, CancellationToken token)
    {
        try
        {
            using var response = await GetAsync(url, HttpCompletionOption.ResponseContentRead, token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return new ManifestAttempt(null, status, RateLimitReset(response));
            }

            return new ManifestAttempt(
                ReleaseManifest.Parse(await response.Content.ReadAsStringAsync(token)), status, null);
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException)
        {
            // expected: 断网、被墙、总预算到期或调用方取消——这一路记成「没有回应」；
            // 调用方取消由 CheckAsync 在汇总时统一抛出，结局由调用方写日志。
            return new ManifestAttempt(null, 0, null);
        }
    }

    /// <summary>
    /// 竞速赢家返回后其余请求被取消、不再 await：给它们挂一个只观察异常的续体，
    /// 免得某个忽略取消令牌的处理器抛出意外异常时漂成 UnobservedTask（O-05）。
    /// </summary>
    private static void ObserveFault(Task task)
        => _ = task.ContinueWith(
            static finished => _ = finished.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>GitHub 的限流回执：403/429 且剩余额度为 0，X-RateLimit-Reset 是解除时刻（Unix 秒）。</summary>
    private static DateTimeOffset? RateLimitReset(HttpResponseMessage response)
    {
        if (response.StatusCode is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
            || !response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            || remaining.FirstOrDefault() != "0"
            || !response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
            || !long.TryParse(reset.FirstOrDefault(), out var seconds)
            || seconds < 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    // Windows can close before their last HTTP callback returns. The next
    // window has a new orchestrator, but still uses the same on-disk files.
    private static readonly Dictionary<string, Task> ActiveDownloads = new(StringComparer.OrdinalIgnoreCase);

    public async Task<(bool Ok, string Error)> DownloadAsync(
        ReleaseManifest release, IProgress<double>? progress, CancellationToken cancel)
    {
        var root = Path.GetFullPath(UpdateStaging.Root(_dataDirectory));
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            if (cancel.IsCancellationRequested) return (false, "已取消。");
            Task previous;
            lock (ActiveDownloads)
            {
                if (ActiveDownloads.TryAdd(root, finished.Task)) break;
                previous = ActiveDownloads[root];
            }
            try { await previous.WaitAsync(TimeSpan.FromSeconds(15), cancel); }
            catch (OperationCanceledException) { return (false, "已取消。"); }
            catch (TimeoutException) { return (false, "上次下载仍在结束，请稍后重试。"); }
        }

        var ready = false;
        try
        {
            if (release.Asset(_channel.AssetName) is not { } asset)
            {
                return (false, $"这个发布（v{release.Version.Text}）没有 {_channel.AssetName}。");
            }

            if (release.SignatureFor(asset.Name) is not { } signatureAsset)
            {
                // 没有签名就没有信任可言——这不是"少了一个可选附件"。
                return (false, $"这个发布（v{release.Version.Text}）没有安装包签名（{asset.Name}.sig），已拒绝安装。");
            }

            if (UpdateApply.HasRecoveryCopy(Path.Combine(root, "backup")))
                return (false, "上次更新留下了恢复备份。请先核对并移出数据目录下的 updates\\backup，再重试。");

            UpdateStaging.Reset(_dataDirectory);
            Directory.CreateDirectory(UpdateStaging.Root(_dataDirectory));

            var partialPath = UpdateStaging.InstallerPath(_dataDirectory) + ".partial";
            await DownloadFileAsync(asset.Url, partialPath, asset.Size, progress, cancel);
            cancel.ThrowIfCancellationRequested();
            File.Move(partialPath, UpdateStaging.InstallerPath(_dataDirectory), overwrite: true);

            // 信任之门开在一切内容检查之前：验不过，大小、校验和、zip
            // 结构一概不看了。
            var signature = await DownloadBytesWithFailover(signatureAsset.Url, cancel);
            var installer = await File.ReadAllBytesAsync(UpdateStaging.InstallerPath(_dataDirectory), cancel);
            if (!UpdateSignature.Verify(installer, signature, _publicKeyPem))
            {
                return (false, "更新包签名不符，已拒绝安装。");
            }

            // 完整性（不是信任）：带了 .sha256 就必须下得来、对得上。
            var checksum = await DownloadChecksumAsync(release, asset, cancel);
            cancel.ThrowIfCancellationRequested();
            var (ok, error) = UpdateStaging.VerifyInstaller(
                UpdateStaging.InstallerPath(_dataDirectory), asset.Size, checksum);
            if (!ok)
            {
                return (false, error);
            }

            UpdateStaging.Extract(
                UpdateStaging.InstallerPath(_dataDirectory), UpdateStaging.StagedDirectory(_dataDirectory));
            cancel.ThrowIfCancellationRequested();
            UpdateStaging.WritePending(_dataDirectory, release);
            ready = true;
            return (true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return (false, cancel.IsCancellationRequested ? "已取消。" : "下载超时，请稍后重试。");
        }
        catch (HttpRequestException failure)
        {
            return (false, "下载失败：" + failure.Message);
        }
        catch (InvalidDataException)
        {
            return (false, "更新包无法解压，请重新下载。");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // expected: 暂存区被占着（前一次下载没停）、磁盘满、没有权限——都收成一句话。
            return (false, "写入失败：" + failure.Message);
        }
        finally
        {
            try { if (!ready) UpdateStaging.TryReset(_dataDirectory); }
            finally
            {
                lock (ActiveDownloads) ActiveDownloads.Remove(root);
                finished.SetResult();
            }
        }
    }

    private async Task<string?> DownloadChecksumAsync(
        ReleaseManifest release, ReleaseAsset asset, CancellationToken cancel)
    {
        if (release.ChecksumFor(asset.Name) is not { } checksumAsset)
        {
            // 发布真的没带校验和：完整性由大小与验签兜底，这不是旁路。
            return null;
        }

        // 带了却下不来 → 换源试尽仍失败才由调用方拒绝并清空。
        // 从前的"下不来就当作没有"正是被删掉的 fail-open。
        return await DownloadStringWithFailover(checksumAsset.Url, cancel);
    }

    /// <summary>单个候选源的时间预算：跑满就换下一个源，半成品留给续传。</summary>
    private static readonly TimeSpan SourceBudget = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 多源下载（用户反馈 2026-10-19：GitHub 直连慢、时坏）：直连打头、镜像垫后，
    /// 一个源出师不利或半路断流就换下一个，半成品字节留给下一个源**续传**
    /// （Range 从已有长度接着要；各源给的是同一条字节流，换源续传不冲突，
    /// 完整性由事后的验签与 SHA-256 把关）。全部源试尽才失败。
    /// </summary>
    private async Task DownloadFileAsync(
        string assetUrl, string path, long expectedSize, IProgress<double>? progress, CancellationToken cancel)
    {
        Exception? last = null;

        foreach (var url in CandidateUrls(assetUrl))
        {
            try
            {
                await DownloadFromAsync(url, path, expectedSize, progress, cancel);
                return;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                // expected: 一个源出师不利（404/被墙/断流/单源超时）——换下一个。
                last = failure;
            }
        }

        throw last ?? new HttpRequestException("no download source succeeded");
    }

    private async Task DownloadFromAsync(
        string url, string path, long expectedSize, IProgress<double>? progress, CancellationToken cancel)
    {
        var have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (expectedSize > 0 && have > expectedSize)
        {
            // 半成品比正身还长（换过版本的残留）：不续，从头来。
            File.Delete(path);
            have = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(_userAgent);
        if (have > 0)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        }

        using var budget = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(SourceBudget);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            have = 0;   // 源没理会续传：从头下。
        }
        else if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable
            && expectedSize > 0 && have == expectedSize)
        {
            return;     // 半成品恰好已经齐了。
        }
        else
        {
            response.EnsureSuccessStatusCode();
        }

        await using var source = await response.Content.ReadAsStreamAsync(budget.Token);
        await using var target = File.Open(path, have > 0 ? FileMode.Append : FileMode.Create);

        var copied = 0L;
        var buffer = new byte[64 * 1024];
        int read;

        while ((read = await source.ReadAsync(buffer, budget.Token)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), budget.Token);
            copied += read;

            if (expectedSize > 0)
            {
                progress?.Report(Math.Min(1.0, (double)(have + copied) / expectedSize));
            }
        }

        // 声明了总长却在 EOF 前短了：连接断在中途——换源重试（半成品可续传）。
        var total = have + copied;
        if (expectedSize > 0 && total < expectedSize)
        {
            throw new IOException($"下载中断：收到 {total} 字节，共 {expectedSize} 字节。");
        }
    }

    private async Task<byte[]> DownloadBytesWithFailover(string url, CancellationToken cancel)
    {
        Exception? last = null;

        foreach (var candidate in CandidateUrls(url))
        {
            try
            {
                using var response = await GetAsync(candidate, HttpCompletionOption.ResponseContentRead, cancel);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                // expected: 换下一个源（签名与校验和都是 KB 级小件）。
                last = failure;
            }
        }

        throw last ?? new HttpRequestException("no download source succeeded");
    }

    private async Task<string> DownloadStringWithFailover(string url, CancellationToken cancel)
    {
        Exception? last = null;

        foreach (var candidate in CandidateUrls(url))
        {
            try
            {
                using var response = await GetAsync(candidate, HttpCompletionOption.ResponseContentRead, cancel);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                // expected: 换下一个源。
                last = failure;
            }
        }

        throw last ?? new HttpRequestException("no download source succeeded");
    }
}
