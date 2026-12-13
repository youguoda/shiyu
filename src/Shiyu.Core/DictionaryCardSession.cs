namespace Shiyu.Core;

/// <summary>
/// 面板上一个词的查询，由界面线程驱动。换方向、重译共用同一张卡；暂时切到改写类时
/// 撤销在途工作，回来只补未完成的阶段。换词、关面板则取消并丢掉整个会话。
/// </summary>
public sealed class DictionaryCardSession(string text, Func<string, IDictionaryApi?> open)
{
    private readonly string _word = text.Trim();
    private CancellationTokenSource? _active;
    private bool _finished;

    public DictionaryCard? Card { get; private set; }
    public event Action? Updated;

    public void Cancel()
    {
        // 先撤销归属，允许立刻重查；旧端口退出前仍可能用到令牌，不能在这里释放。
        var old = _active;
        _active = null;
        old?.Cancel();
    }

    public async Task RequestAsync()
    {
        if (_finished || _active is not null) return;

        using var source = _active = new CancellationTokenSource();
        var token = source.Token;
        try
        {
            var api = open(_word);
            using var connection = api as IDisposable;
            if (api is null || token.IsCancellationRequested) return;

            if (Card is null)
            {
                var card = await api.LookupAsync(DictionaryWord.LookupKey(_word), token);
                if (token.IsCancellationRequested || card is null) return;

                Card = card;
                Updated?.Invoke();
            }

            if (token.IsCancellationRequested || api is not IDictionaryEnricher enricher) return;
            var richer = await enricher.EnrichAsync(Card, token);
            if (token.IsCancellationRequested || richer is null) return;

            Card = richer;
            Updated?.Invoke();
        }
        catch (Exception)
        {
            // expected: 端口已在各自入口诊断故障。组装、查询或补例句失败都不影响翻译和已到的卡。
        }
        finally
        {
            if (ReferenceEquals(_active, source))
            {
                _active = null;
                _finished = true;
            }
        }
    }
}
