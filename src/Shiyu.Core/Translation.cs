namespace Shiyu.Core;

public sealed record TranslationRequest(string Text, string TargetLanguage)
{
    /// <summary>Null asks the backend to work it out from the text.</summary>
    public string? SourceLanguage { get; init; }

    /// <summary>手动换向和回声重试互换同一对语言。自动来源使用面板显示的本地判断。</summary>
    public TranslationRequest SwapDirection()
    {
        var target = string.IsNullOrWhiteSpace(SourceLanguage)
            ? LanguageGuess.FromText(Text).LanguageName : SourceLanguage;
        if (target is null || target.Equals(TargetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            target = TargetLanguage.Equals("English", StringComparison.OrdinalIgnoreCase) ? "Chinese" : "English";
        }

        return this with { SourceLanguage = TargetLanguage, TargetLanguage = target };
    }

    /// <summary>
    /// 提示词模板（票 42），默认是内置的标准模板。传的是解析好的模板对象而不是
    /// id，Core 不必回头去读设置；回声换向重试用 <c>with</c> 复制请求，模板随之保留。
    /// </summary>
    public PromptTemplate Template { get; init; } = PromptTemplates.Standard;

    private double? _temperature;

    /// <summary>
    /// 采样温度。调用方没有指定时跟随模板（标准与正式 <see cref="TranslationPrompt.DefaultTemperature"/>，
    /// 口语与改写类 0.3）；指定了就是调用方的覆盖，模板不再插手。
    /// </summary>
    public double Temperature
    {
        get => _temperature ?? Template.Temperature;
        init => _temperature = value;
    }
}

/// <summary>
/// A translation backend.
///
/// Streaming from the very first version, deliberately: retrofitting a stream
/// into a blocking interface means changing every caller, every view and every
/// test at once. The user should be reading while the rest is still arriving.
/// </summary>
public interface ITranslationBackend
{
    /// <summary>Only prompt-based results may contain model-added labels,
    /// quotes or notes. A literal translation treats those as user content.</summary>
    bool MayAddPromptWrapping => true;

    /// <summary>
    /// Yields the translation in pieces as they arrive. Implementations throw
    /// <see cref="TranslationFailedException"/> for anything the user needs to
    /// be told about.
    /// </summary>
    IAsyncEnumerable<string> TranslateAsync(TranslationRequest request, CancellationToken cancellation);
}

public sealed class TranslationFailedException(string message, Exception? inner = null)
    : Exception(message, inner);

internal static class TranslationCancellation
{
    // Aborting an HTTP stream can close its reader instead of throwing OCE.
    // Do not classify unrelated errors (or the backend's own timeout) as a stop.
    internal static bool IsCallerStop(CancellationToken caller, Exception failure) =>
        caller.IsCancellationRequested && failure is OperationCanceledException or HttpRequestException
            or IOException or TimeoutException or TranslationFailedException;
}
