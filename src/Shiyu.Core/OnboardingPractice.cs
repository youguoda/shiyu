namespace Shiyu.Core;

/// <summary>Use the bar's real search against three disposable rows. No clipboard, paste target or model port.</summary>
public sealed class OnboardingPractice : IDisposable
{
    private readonly EntryStore _samples = EntryStore.Open(":memory:");
    private readonly long _target;
    private IReadOnlyList<Entry> _matches = [];

    public OnboardingPractice()
    {
        var at = DateTimeOffset.UnixEpoch;
        _samples.Append("周一例会改到下午三点", null, at);
        _target = _samples.Append("周五会议号：8652", null, at.AddMinutes(1)).Id;
        _samples.Append("下周出差，记得订车票", null, at.AddMinutes(2));
    }

    public string? Received { get; private set; }

    public IReadOnlyList<Entry> Search(string query)
    {
        Received = null;
        return _matches = _samples.Find(new HistoryFilter { Query = query }, 3);
    }

    public bool TryReceive(long id)
    {
        var entry = _matches.FirstOrDefault(row => row.Id == id);
        Received = entry?.Text;
        return entry?.Id == _target;
    }

    public static string TranslationNotice(AppSettings settings)
    {
        if (settings.TranslationBackend == TranslationBackendKind.Free)
            return "实际翻译会把原文发给微软必应，若不可用则发给腾讯交互翻译。";
        var url = settings.TranslationBackend == TranslationBackendKind.Relay && RelayChannel.Available
            ? settings.RelayEndpoint : settings.BackendBaseUrl;
        if (!KeyOrigin.IsServiceAddress(url))
            return "尚未配置有效的翻译服务。可选免费引擎（微软必应，备用腾讯）或自备密钥。";
        return settings.IsTranslationConfigured
            ? $"实际翻译会把原文发给 {KeyOrigin.Of(url)}。"
            : $"当前服务地址为 {KeyOrigin.Of(url)}，尚未配置完成。";
    }

    public void Dispose() => _samples.Dispose();
}
