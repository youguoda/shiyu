namespace Shiyu.Core;

/// <summary>Times from the same start, not durations to add up. No provider content is retained.</summary>
public sealed record ModelSpeedResult(TimeSpan? FirstPacket, TimeSpan? FirstText, TimeSpan? Completed, string? Error,
    int? CompletionTokens = null);

/// <summary>One explicitly requested translation, with no automatic retries, clipboard or history.</summary>
public sealed class ModelSpeedTest(TimeProvider? time = null)
{
    public const string Sample = "The meeting starts at nine.";
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private long _start;
    private bool _started;
    private TimeSpan? _firstText;
    private TimeSpan Elapsed => _clock.GetElapsedTime(_start);

    // Called by the view when it actually draws the first piece. A buffered
    // response may have ended already. No render callback means no UI sample.
    public TimeSpan? Rendered { get; private set; }
    public void MarkRendered()
    {
        if (_firstText.HasValue) Rendered ??= Elapsed;
    }

    public static string? Validate(ServiceForm form)
    {
        if (form.NeedsOwnKey) return "请先填写这家服务商的密钥。";
        var options = form.Options;
        if (!options.IsConfigured) return "请先填好服务地址、模型与密钥。";
        if (!KeyOrigin.IsServiceAddress(options.BaseUrl))
            return "请检查服务地址，使用不含账号、查询参数或片段的 HTTP(S) 地址。";
        return null;
    }

    public async Task<ModelSpeedResult> RunAsync(ServiceForm form, ProviderPreset? preset, HttpClient http,
        Action<string> firstText, CancellationToken cancellation = default, Action? firstPacket = null)
    {
        if (_started) throw new InvalidOperationException("每次测速需要独立的计时器。");
        _started = true;
        cancellation.ThrowIfCancellationRequested();
        if (Validate(form) is { } error) return new(null, null, null, error);
        var options = form.Options;
        if (preset?.Matches(options.BaseUrl, options.Model) != true) preset = null;

        TimeSpan? packet = null;
        TimeSpan? completed = null;
        var timing = new OpenAiCompatibleBackend.Measurement(() =>
        {
            packet = Elapsed;
            firstPacket?.Invoke();
        }, () => completed = Elapsed);
        using var backend = new OpenAiCompatibleBackend(options, http, extraBody: preset?.ExtraBody,
            maxTemperature: preset?.MaxTemperature, sendTemperature: preset?.SendTemperature ?? true) { Timing = timing };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        _start = _clock.GetTimestamp();

        ModelSpeedResult Fail(string reason) => new(packet, _firstText, null, reason);
        try
        {
            await foreach (var piece in backend.TranslateAsync(new TranslationRequest(Sample, "Chinese"), deadline.Token))
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (_firstText.HasValue || !TextBoundaries.HasReadableText(piece)) continue;
                _firstText = Elapsed;
                firstText(piece);
            }
            deadline.Token.ThrowIfCancellationRequested();
            if (timing.RejectedStatus is { } code)
                return Fail(code switch
                {
                    401 or 403 => "请核对接口密钥、模型权限和可用额度。",
                    402 => "服务额度不足，请查看服务商账户。",
                    404 => "服务地址或模型名不正确。",
                    429 => "请求过于频繁，请稍后再测。",
                    _ => $"服务暂时不可用（{code}），请稍后再测。",
                });
            if (timing.Failure is { } failure) return Fail(failure);
            if (_firstText is null) return Fail("未收到可读正文，请确认模型支持流式输出。");
            if (completed is null) return Fail("未收到流式结束标记，无法确认是否完整。");
            return new(packet, _firstText, completed, null, timing.CompletionTokens);
        }
        catch (Exception failure) when (TranslationCancellation.IsCallerStop(cancellation, failure))
        {
            // expected: stopping a pending HTTP read can also surface as IO failure.
            throw new OperationCanceledException(cancellation);
        }
        catch (Exception failure) when (failure is OperationCanceledException or TimeoutException
            || deadline.IsCancellationRequested || failure.InnerException is TimeoutException)
        {
            // expected: show the timed-out stage, not the provider's raw exception.
            return Fail(packet is null ? "等待首包超时，请检查地址或网络。" : "流式响应超时，请稍后再测。");
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException or TranslationFailedException)
        {
            // expected: distinguish a failed connection from an interrupted reply.
            return Fail(packet is null ? "无法连接服务，请检查网络与地址。" : "连接中断，测速未完成。");
        }
        catch (Exception failure) when (failure is FormatException or ArgumentException)
        {
            // expected: malformed input may be in the message; keep it out of diagnostics.
            return Fail("请检查服务地址和凭据格式。");
        }
    }
}
