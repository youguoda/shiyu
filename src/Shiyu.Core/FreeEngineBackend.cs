using System.Runtime.CompilerServices;

namespace Shiyu.Core;

/// <summary>
/// 免费引擎的用户可见文案（票 41）。每一条都以「免费引擎」开头——
/// <see cref="TranslationUserErrorMapper"/> 据此把它们归 Other、保留原措辞与「重试」，
/// 不让"改用自备密钥"里的"密钥"二字被误判成 Auth。新增文案务必同样开头；
/// 测试按反射遍历这里的每一条常量。
/// </summary>
public static class FreeEngineMessages
{
    /// <summary>分类器认的前缀。</summary>
    public static readonly string Prefix = "免费引擎";

    /// <summary>总长超过 <see cref="FreeEngineBackend.MaxTextChars"/>（有测试钉住两处数字一致）。</summary>
    public const string TooLong = "免费引擎单次最多翻译 5000 字，长文请改用自备密钥。";

    /// <summary>必应与腾讯都没有给出译文。</summary>
    public const string Unavailable = "免费引擎暂时不可用：微软和腾讯都未能提供译文，稍后再试，或在 设置 → 翻译 换一种翻译方式。";

    public const string TencentTimeout = "免费引擎暂时不可用：微软必应未能提供译文，腾讯交互翻译超时。请稍后重试，或在 设置 → 翻译 换一种翻译方式。";

    public const string TencentBusy = "免费引擎暂时不可用：腾讯交互翻译繁忙，已暂停请求。请稍后重试。";
    public const string TencentIncomplete = "免费引擎返回的译文不完整。请重试，或在 设置 → 翻译 换一种翻译方式。";
    public const string TencentRefused = "免费引擎暂时不可用：腾讯交互翻译未接受本次请求。请稍后重试。";
    public const string TencentCooling = "免费引擎暂时不可用：微软必应不可用，腾讯交互翻译已暂停请求。请稍后重试。";

    /// <summary>语言不在码表里（设置文件被手改过一类的情形）。</summary>
    public static string UnsupportedLanguage(string name)
        => $"免费引擎暂不支持语言「{name}」：请在 设置 → 翻译 里换一个，或改用自备密钥。";
}

/// <summary>
/// 必应失败后记五分钟，期间的新翻译直接走腾讯。腾讯超时或明确繁忙时短暂停用，
/// 不让每次重试都卡在同一个备用通道上。进程级（后端每次翻译都新建）；时钟可注入。
/// </summary>
internal sealed class FreeEngineHealth(TimeProvider clock)
{
    internal static readonly TimeSpan BingCooldown = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan TencentCooldown = TimeSpan.FromSeconds(30);

    internal static FreeEngineHealth Shared { get; } = new(TimeProvider.System);

    private readonly object _gate = new();
    private DateTimeOffset _bingUnhealthyUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _tencentUnhealthyUntil = DateTimeOffset.MinValue;
    private bool _bingTransportFailure;

    internal bool BingHealthy => Cooldowns.Bing is null;

    /// <summary>按同一时刻判断两家能否尝试；null 表示不在冷却中。</summary>
    internal (DateTimeOffset? Bing, DateTimeOffset? Tencent) Cooldowns
    {
        get
        {
            lock (_gate)
            {
                var now = clock.GetUtcNow();
                return (_bingUnhealthyUntil > now ? _bingUnhealthyUntil : null,
                    _tencentUnhealthyUntil > now ? _tencentUnhealthyUntil : null);
            }
        }
    }

    internal void MarkBingUnhealthy(Exception? failure = null)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            // 并发的网络错误不能把尚未到期的限流等服务错误覆盖成可提前重试。
            if (_bingUnhealthyUntil <= now || _bingTransportFailure)
            {
                _bingTransportFailure = failure is TimeoutException or HttpRequestException
                {
                    StatusCode: null,
                    HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError,
                };
            }

            _bingUnhealthyUntil = now + BingCooldown;
        }
    }

    internal void PauseTencent(bool timedOut, System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var until = now + TencentCooldown;
            if (retryAfter?.Date is { } date && date > until) until = date;
            if (retryAfter?.Delta is { } delay && delay > TencentCooldown) until = now + delay;
            // A later, overlapping timeout cannot shorten a server's rate limit.
            if (until > _tencentUnhealthyUntil) _tencentUnhealthyUntil = until;
            // 只在必应也曾超时或未连通时，允许下一次翻译重新走主通道。
            // 本次不回切；HTTP 拒绝、限流、协议错误等仍完整冷却五分钟。
            if (timedOut && _bingTransportFailure)
            {
                _bingUnhealthyUntil = DateTimeOffset.MinValue;
            }
        }
    }
}

/// <summary>
/// 免费引擎（票 41、ADR-0013）：零配置的翻译方式——微软必应翻译的网页接口为主，
/// 腾讯交互翻译（TranSmart）自动兜底。不注册、不填密钥、不依赖我们部署任何服务端。
///
/// 它<b>不实现 <see cref="IStreamingModel"/></b>：网页翻译没有 prompt，不是通用模型。
/// 因此 Agent 动作、管理窗批量翻译、LLM 词典永远拿不到它——它们要的是
/// <see cref="IStreamingModel"/>，动作和解释都由 <see cref="AppSettings.BuildOwnKeyModel"/>
/// 使用当次确认的自备模型配置构造。
///
/// 流程：整段按段落与句末切块（首块小、其后大，见 <see cref="FreeEngineChunker"/>），
/// 逐块顺序翻译，每块的译文一到就经共用的 <see cref="StreamingSlicer"/> 吐出——长文
/// 实测要 9 秒，不渐进输出面板会一直空等。必应在第 k 块失败（网络、超时、解析失败、
/// 强刷后仍是 205、5xx、429）时，本次从第 k 块起全部改走腾讯，中途不再切回，并把必应
/// 记为不健康五分钟（两家均超时时的例外见 <see cref="FreeEngineHealth"/>）。用户取消永远不算失败。
/// </summary>
public sealed class FreeEngineBackend : ITranslationBackend
{
    bool ITranslationBackend.MayAddPromptWrapping => false;

    /// <summary>总长上限：超出时给人话，建议改用自备密钥。</summary>
    public const int MaxTextChars = 5000;

    /// <summary>单块超时。必应实测 1392 字要 9 秒，所以块要切小，而不是把超时调大。</summary>
    internal static readonly TimeSpan DefaultChunkTimeout = TimeSpan.FromSeconds(8);

    private readonly IWholeTextTranslator _bing;
    private readonly IWholeTextTranslator _tencent;
    private readonly FreeEngineHealth _health;
    private readonly FreeEngineStatus _status;
    private readonly TimeSpan _chunkTimeout;
    private readonly Func<TimeSpan> _pieceDelay;
    private readonly int _firstChunkChars;
    private readonly int _chunkChars;

    /// <summary>
    /// 生产用：连接池是进程共用的 <see cref="HttpClients.Shared"/>，会话缓存与健康记录
    /// 也是进程级的——本类每次翻译都会被新建，状态不能放在实例上。
    /// </summary>
    public FreeEngineBackend()
        : this(
            new BingWebTranslator(HttpClients.Shared, BingSessionCache.Shared),
            new TransmartTranslator(HttpClients.Shared),
            FreeEngineHealth.Shared,
            status: FreeEngineStatus.Shared)
    {
    }

    internal FreeEngineBackend(
        IWholeTextTranslator bing,
        IWholeTextTranslator tencent,
        FreeEngineHealth health,
        TimeSpan? chunkTimeout = null,
        Func<TimeSpan>? pieceDelay = null,
        int firstChunkChars = FreeEngineChunker.FirstChunkChars,
        int chunkChars = FreeEngineChunker.ChunkChars,
        FreeEngineStatus? status = null)
    {
        _bing = bing;
        _tencent = tencent;
        _health = health;
        _status = status ?? new FreeEngineStatus(health, TimeProvider.System);
        _chunkTimeout = chunkTimeout ?? DefaultChunkTimeout;
        _pieceDelay = pieceDelay ?? (() => StreamingSlicer.PieceInterval);
        _firstChunkChars = firstChunkChars;
        _chunkChars = chunkChars;
    }

    public async IAsyncEnumerable<string> TranslateAsync(
        TranslationRequest request,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        // 前置检查：注定被拒的请求不值当发出去，也不值当让用户等。
        if (request.Text.Length > MaxTextChars)
        {
            throw new TranslationFailedException(FreeEngineMessages.TooLong);
        }

        var target = Resolve(request.TargetLanguage);
        var source = string.IsNullOrWhiteSpace(request.SourceLanguage) ? null : Resolve(request.SourceLanguage);

        var plan = FreeEngineChunker.Split(request.Text, _firstChunkChars, _chunkChars);
        if (plan.Chunks.Count == 0)
        {
            yield break;
        }

        cancellation.ThrowIfCancellationRequested();
        var onTencent = !_health.BingHealthy;
        Exception? bingFailure = null;
        var previous = string.Empty;

        for (var index = 0; index < plan.Chunks.Count; index++)
        {
            var chunk = plan.Chunks[index];
            string? translated = null;

            if (!onTencent)
            {
                var attempt = await AttemptAsync(FreeEngineName.Bing, chunk.Text, source, target, cancellation);
                if (attempt.Text is not null)
                {
                    translated = attempt.Text;
                }
                else
                {
                    // 第 index 块起全部改走腾讯，中途不再切回；必应记五分钟不健康。
                    bingFailure = attempt.Failure;
                    onTencent = true;
                    _health.MarkBingUnhealthy(bingFailure);
                    _status.RecordBingFailure(_health.Cooldowns.Tencent is not null);
                    Log.Event(LogEvent.TranslationFailed, attempt.Failure!, ("engine", 1), ("chunk", index));
                }
            }

            if (translated is null)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_health.Cooldowns.Tencent is not null)
                {
                    // 没请求就不记作又一次腾讯失败，也不延长冷却。
                    throw new TranslationFailedException(FreeEngineMessages.TencentCooling, bingFailure);
                }

                var attempt = await AttemptAsync(FreeEngineName.Tencent, chunk.Text, source, target, cancellation);
                if (attempt.Text is null)
                {
                    var issue = attempt.Failure switch
                    {
                        TimeoutException => FreeEngineIssue.Timeout,
                        FreeEngineException reason => reason.Issue,
                        _ => FreeEngineIssue.Unavailable,
                    };
                    if (issue is FreeEngineIssue.Timeout or FreeEngineIssue.Busy)
                    {
                        _health.PauseTencent(issue == FreeEngineIssue.Timeout, (attempt.Failure as FreeEngineException)?.RetryAfter);
                        Log.Event(LogEvent.TranslationFailed, attempt.Failure!, ("engine", 2), ("chunk", index));
                    }

                    _status.RecordUnavailable(issue);
                    var message = issue switch
                    {
                        FreeEngineIssue.Timeout => FreeEngineMessages.TencentTimeout,
                        FreeEngineIssue.Busy => FreeEngineMessages.TencentBusy,
                        FreeEngineIssue.Incomplete => FreeEngineMessages.TencentIncomplete,
                        FreeEngineIssue.Refused => FreeEngineMessages.TencentRefused,
                        _ => FreeEngineMessages.Unavailable,
                    };
                    throw new TranslationFailedException(message, Combine(bingFailure, attempt.Failure));
                }

                translated = attempt.Text;
            }

            // 块间的分隔：段落换行原样、句间空白按译文的文字系统来；末块带上原文末尾的空白。
            var lead = index switch
            {
                0 => plan.Prefix,
                _ when plan.Chunks[index - 1].HardCut => string.Empty,
                _ => FreeEngineChunker.Between(plan.Chunks[index - 1].Separator, previous, translated),
            };
            var tail = index == plan.Chunks.Count - 1 ? chunk.Separator : string.Empty;
            previous = translated;

            var pieces = StreamingSlicer.Split(lead + translated + tail);
            for (var piece = 0; piece < pieces.Count; piece++)
            {
                if (piece > 0)
                {
                    // 片间节奏按整段预算来（StreamingSlicer.Cadence）：短块保持 35ms
                    // 的小步，片多的载体（短句字幕）把等待压进总预算，不再按句数线性
                    // 叠加。_pieceDelay() 是单片上限（生产恒为 35ms；测试注入零即不等）。
                    await Task.Delay(
                        StreamingSlicer.Cadence(pieces.Count, plan.Chunks.Count, _pieceDelay()),
                        cancellation);
                }

                yield return pieces[piece];
            }
        }

        // 整段译完才算一次成功（评审 2026-10-16 F-14）；中途取消不记。
        cancellation.ThrowIfCancellationRequested();
        _status.RecordSuccess(onTencent ? FreeEngineName.Tencent : FreeEngineName.Bing);
    }

    /// <summary>
    /// 预热（票 41）：当前翻译方式是免费引擎时，徽标出现或翻译热键按下的那一刻，
    /// 会话缺失或快过期就在后台取一次。不设定时器；失败不提示。调用方在 UI 线程上
    /// 调它也没关系——真正的工作在后台任务里。
    /// </summary>
    public static void WarmUp(AppSettings settings)
        => _ = Task.Run(() => WarmUpAsync(settings, BingSessionCache.Shared, FreeEngineHealth.Shared));

    /// <summary>
    /// 预热的判断与动作：只有选了免费引擎、两家都不在冷却、会话缺失或快过期才取；
    /// 腾讯超时后若允许提前尝试必应，也留给下一次翻译，不主动发请求。
    /// 其余一律什么都不做——没选免费引擎就不替用户联系微软，哪怕只是取一个页面。
    /// </summary>
    internal static Task WarmUpAsync(AppSettings settings, BingSessionCache sessions, FreeEngineHealth health)
        => settings.TranslationBackend == TranslationBackendKind.Free
            && health.Cooldowns is (null, null)
            && sessions.NeedsFetch
                ? sessions.WarmAsync()
                : Task.CompletedTask;

    private static FreeEngineLanguage Resolve(string name)
        => FreeEngineLanguages.Find(name)
            ?? throw new TranslationFailedException(FreeEngineMessages.UnsupportedLanguage(name));

    private readonly record struct Attempt(string? Text, Exception? Failure);

    /// <summary>
    /// 让一家引擎译一块，单块限时。用户取消原样抛出——永远不算失败、不触发兜底；
    /// 其余一切（网络、超时、形状不对、空译文）折成一次失败交回调用方裁决。
    /// </summary>
    private async Task<Attempt> AttemptAsync(
        FreeEngineName name,
        string text,
        FreeEngineLanguage? source,
        FreeEngineLanguage target,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(_chunkTimeout);

        try
        {
            var engine = name == FreeEngineName.Bing ? _bing : _tencent;
            var translated = await engine.TranslateAsync(text, source, target, limit.Token);
            limit.Token.ThrowIfCancellationRequested();

            // 非空的原文换来空的译文，不是"没有可译的"，是这家没给出结果。
            return string.IsNullOrWhiteSpace(translated)
                ? new Attempt(null, new FreeEngineException("引擎返回了空的译文"))
                : new Attempt(translated, null);
        }
        catch (Exception failure)
        {
            // expected: 用户取消直接抛出；其余失败随 Attempt 交给上层记录并决定兜底或报错。
            cancellation.ThrowIfCancellationRequested();

            // 腾讯的超时详情也进诊断日志，只带预算和固定阶段，不用底层异常里的文本。
            if (failure is OperationCanceledException || (name == FreeEngineName.Tencent && failure is TimeoutException))
            {
                var stage = failure is TransmartTranslator.Interrupted interrupted ? $"，{interrupted.Stage}" : "";
                return new Attempt(null, new TimeoutException(
                    $"{FreeEngineStatus.NameOf(name)}单块翻译超时（限时 {_chunkTimeout.TotalMilliseconds:0} 毫秒{stage}）"));
            }

            return new Attempt(null, failure);
        }
    }

    /// <summary>两家各自的原因都带上（「复制错误详情」里两家都看得见）；只有一家就是它自己。</summary>
    private static Exception? Combine(Exception? bing, Exception? tencent)
        => bing is null ? tencent : tencent is null ? bing : new AggregateException(bing, tencent);
}
