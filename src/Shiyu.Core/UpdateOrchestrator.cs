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
    /// 检查只取一个 KB 级清单：API 与清单候选（直连 + 镜像）同时出发、共用一个
    /// 总预算，先到先得。一条路十几秒没回应不再挡住早已可用的镜像，最坏也只等
    /// 这一个预算，别让窗口转一分多钟。
    /// </summary>
    internal static readonly TimeSpan DefaultCheckBudget = TimeSpan.FromSeconds(15);

    /// <summary>检查的总预算；测试注入毫秒级，生产沿用默认 15 秒。</summary>
    internal TimeSpan CheckBudget { get; init; } = DefaultCheckBudget;

    private readonly record struct ManifestAttempt(
        ReleaseManifest? Release, int Status, DateTimeOffset? LimitedUntil);

    /// <summary>
    /// 最新发布：API 与发布附带的 latest.json 各候选（直连打头、镜像垫后）同时竞速，
    /// 第一个有效清单胜出并取消其余请求；全部失败时仍按 API 状态 + 最后一路清单状态
    /// 汇总，与串行尝试时的字段语义一致。清单不签名也无妨：信任只认安装包字节的验签，
    /// 清单错了顶多装不上。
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

        // 候选是固定清单（API + 直连 + 3 个镜像，最多 5 路），全部同时出发即为有界
        // 并发；只发这一轮，不重试、不轮询。所有请求共用同一个总预算，一个有效结果
        // 胜出即取消其余。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(CheckBudget);
        var token = budget.Token;

        var api = FetchManifestAsync(apiUrl, token);
        var manifests = manifestUrls.Select(url => FetchManifestAsync(url, token)).ToArray();
        // 兜底死线：即使某个自定义 handler 不理会取消令牌，总预算一到也必须收场。
        var expiry = Task.Delay(Timeout.InfiniteTimeSpan, token);
        Task[] all = [api, .. manifests, expiry];
        var racing = new List<Task>(all);

        ManifestAttempt? apiOutcome = null;
        var manifestOutcomes = new ManifestAttempt[manifests.Length];
        try
        {
            while (racing.Count > 1)
            {
                var finished = await Task.WhenAny(racing);
                if (ReferenceEquals(finished, expiry))
                {
                    break;
                }

                racing.Remove(finished);
                var attempt = await (Task<ManifestAttempt>)finished;
                cancel.ThrowIfCancellationRequested();

                var manifestIndex = Array.FindIndex(manifests, candidate => ReferenceEquals(candidate, finished));
                if (manifestIndex < 0)
                {
                    apiOutcome = attempt;
                }
                else
                {
                    manifestOutcomes[manifestIndex] = attempt;
                }

                if (attempt.Release is not { } release)
                {
                    continue;
                }

                // API 胜出：与串行时一致，清单一路不计入（manifest=0）。
                if (manifestIndex < 0)
                {
                    return new UpdateCheck(release, attempt.Status, 0, null);
                }

                // 清单胜出：API 若已带着有效发布跑完，仍以首选的 API 为准（不让
                // WhenAny 的调度随机性改变结果来源）；API 若已跑完但没有发布（如
                // 403 限流），照实记它的状态；还在路上则记 0（没有回应）。
                if (api.IsCompletedSuccessfully && api.Result.Release is { } apiRelease)
                {
                    return new UpdateCheck(apiRelease, api.Result.Status, 0, null);
                }

                var apiStatus = api.IsCompletedSuccessfully ? api.Result.Status : 0;
                return new UpdateCheck(release, apiStatus, attempt.Status, null);
            }

            // 全部候选都没拿出有效清单（都跑完但都失败，或总预算/死线到点）：已经跑完
            // 的候选照常计入；没跑完的一律按「没有回应」（状态 0）处理——与旧实现里
            // 那一路超时的结果一致。
            cancel.ThrowIfCancellationRequested();
            if (apiOutcome is null && api.IsCompletedSuccessfully)
            {
                apiOutcome = api.Result;
            }

            for (var i = 0; i < manifests.Length; ++i)
            {
                if (manifestOutcomes[i] == default && manifests[i].IsCompletedSuccessfully)
                {
                    manifestOutcomes[i] = manifests[i].Result;
                }
            }

            if (apiOutcome is { Release: { } apiReleaseAtDeadline })
            {
                return new UpdateCheck(apiReleaseAtDeadline, apiOutcome.Value.Status, 0, null);
            }

            var winnerIndex = Array.FindIndex(manifestOutcomes, outcome => outcome.Release is not null);
            if (winnerIndex >= 0)
            {
                return new UpdateCheck(
                    manifestOutcomes[winnerIndex].Release,
                    apiOutcome?.Status ?? 0,
                    manifestOutcomes[winnerIndex].Status,
                    null);
            }
        }
        finally
        {
            // 赢家返回或异常退出都要取消其余候选，并确认它们的异常被观察过。
            budget.Cancel();
            foreach (var task in all)
            {
                ObserveFault(task);
            }
        }

        cancel.ThrowIfCancellationRequested();
        var manifestStatus = manifestOutcomes.Length > 0 ? manifestOutcomes[^1].Status : 0;
        return new UpdateCheck(null, apiOutcome?.Status ?? 0, manifestStatus, apiOutcome?.LimitedUntil);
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
