namespace Shiyu.Core;

/// <summary>
/// 一扇编辑器内的阅读路径。返回后从别处再问，旧分支仍可从本窗口的列表找回。
/// 只保存本地快照，不构造模型上下文、不写磁盘。
/// </summary>
public sealed class ResultTrail
{
    private sealed record Page(ResultDraft Draft, string Baseline, int Parent, bool Incomplete = false, double Offset = 0);
    private readonly List<Page> _pages;

    public ResultTrail(string text) => _pages = [new Page(new ResultDraft(text), text, -1)];

    public int Current { get; private set; }
    public int Count => _pages.Count;
    public int Parent => _pages[Current].Parent;
    public ResultDraft Draft => _pages[Current].Draft;
    public double VerticalOffset => _pages[Current].Offset;
    public bool Changed(int index) => _pages[index].Draft.Text != _pages[index].Baseline;
    public bool HasChanges => _pages.Any(p => p.Draft.Text != p.Baseline);

    public void Capture(ResultDraft draft, double? offset = null)
        => _pages[Current] = _pages[Current] with { Draft = draft, Offset = offset ?? VerticalOffset };

    public void Navigate(int index)
    {
        if (index >= 0 && index < Count) Current = index;
    }

    /// <summary>仅收到实际正文才建立新页。空答、首字前停止都留在原选区。</summary>
    public void AddAnswer(string text, bool incomplete = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _pages.Add(new Page(new ResultDraft(text), text, Current, incomplete));
        Current = Count - 1;
    }

    public string Label(int index)
    {
        var parent = _pages[index].Parent;
        var title = index == 0 ? "编辑文本" : $"解释 {index} · 来自{(parent == 0 ? "原文" : $"解释 {parent}")}";
        if (_pages[index].Incomplete) title += " · 未完成";
        return Changed(index) ? title + " · 已修改" : title;
    }
}
