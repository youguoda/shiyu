namespace Shiyu.Core;

/// <summary>
/// 大文本的只读分块（预览窗、历史详情与全屏预览共用）：把一整篇文本切成
/// 若干块分别交给控件排版，首屏只排可见块，滚动到哪排到哪。
///
/// 切分本身是纯字符串运算：
/// - <see cref="Split"/> 的拼接结果与原文本逐字符相等（不丢字符、不拆代理对、
///   不把 CRLF 拆开）；
/// - <see cref="Display"/> 在显示前删掉非末块末尾的那个换行（或行尾空白）：
///   WPF 的 <c>TextBlock</c> 对每块单独排版时，块内「换行数 + 1」才是行数；
///   若把块尾换行留着，每个块边界都会多出一条空行，整篇高度与块间空白
///   都会和单块排版对不上。切在换行处的块去掉这一个换行后，各行行高与
///   整篇排版一致，块与块之间也没有额外间距。
/// </summary>
public static class TextChunks
{
    /// <summary>超过这个字符数才走分块视图；短文本保持原来的整块控件（探针与视觉零风险）。</summary>
    public const int ThresholdChars = 4000;

    /// <summary>单块上限（UTF-16 字符）。约 50–60 行中文，单块排版 1–2 ms。</summary>
    public const int ChunkChars = 1400;

    /// <summary>文本是否需要走分块视图。null 与短文本返回 false。</summary>
    public static bool NeedsChunking(string? text) => text is { Length: > ThresholdChars };

    /// <summary>
    /// 把文本切成若干块，块按顺序拼接后与原文逐字符相等。
    /// 切点优先选在换行之后（不晚于 <paramref name="maxChars"/>，且不早于
    /// 三分之一块长），其次选在空白之后（同样不拆词），都不行才硬切。
    /// 硬切不会拆开 UTF-16 代理对，也不会落在 CRLF 中间。
    /// </summary>
    public static IReadOnlyList<string> Split(string text, int maxChars = ChunkChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);

        if (text.Length == 0)
        {
            return [];
        }

        var chunks = new List<string>(Math.Max(1, text.Length / maxChars + 1));
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + maxChars);
            if (end < text.Length)
            {
                var floor = start + Math.Max(1, maxChars / 3);
                var cut = -1;
                for (var i = end - 1; i >= floor; i--)
                {
                    if (text[i] == '\n')
                    {
                        cut = i + 1;
                        break;
                    }
                }

                if (cut < 0)
                {
                    for (var i = end - 1; i >= floor; i--)
                    {
                        if (char.IsWhiteSpace(text[i]) && text[i] is not ('\r' or '\n'))
                        {
                            cut = i + 1;
                            break;
                        }
                    }
                }

                if (cut > start && cut <= end)
                {
                    end = cut;
                }
            }

            if (end < text.Length)
            {
                // 不拆代理对：低代理不能单独起块。
                if (end > start && char.IsLowSurrogate(text[end]) && char.IsHighSurrogate(text[end - 1]))
                {
                    end--;
                }

                // 不拆 CRLF：'\r' 留在上一块末尾、'\n' 起头会让下一块多一行。
                if (end > start && text[end] == '\n' && text[end - 1] == '\r')
                {
                    end--;
                }

                // 极端情形（maxChars 很小且切点落进代理对）：宁可多带一个字符也不拆。
                if (end > start && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                {
                    end++;
                }
            }

            if (end <= start)
            {
                // 极端情形（maxChars 小到切点总落在代理对中间）：把整对字符合进这一块，
                // 宁可这一块比 maxChars 多一个字符，也不留下半个字符。
                end = start + 1 < text.Length && char.IsHighSurrogate(text[start]) && char.IsLowSurrogate(text[start + 1])
                    ? start + 2
                    : Math.Min(text.Length, start + 1);
            }

            chunks.Add(text.Substring(start, end - start));
            start = end;
        }

        return chunks;
    }

    /// <summary>
    /// 显示用分块：块顺序与 <see cref="Split"/> 一致，只在非末块末尾去掉一个
    /// 换行（CRLF 两个字符一起）或行尾空格/制表符，让块排版的总行数与整篇一致。
    /// 去掉后为空的块保留原样（该块只有空白，保留才不会吞行）。
    /// </summary>
    public static IReadOnlyList<string> Display(string text, int maxChars = ChunkChars)
    {
        var chunks = Split(text, maxChars);
        if (chunks.Count <= 1)
        {
            return chunks;
        }

        var display = new List<string>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            display.Add(i == chunks.Count - 1 ? chunks[i] : TrimBoundary(chunks[i]));
        }

        return display;
    }

    private static string TrimBoundary(string chunk)
    {
        string trimmed;
        if (chunk.EndsWith("\r\n", StringComparison.Ordinal))
        {
            trimmed = chunk[..^2];
        }
        else if (chunk.EndsWith('\n') || chunk.EndsWith('\r'))
        {
            trimmed = chunk[..^1];
        }
        else
        {
            trimmed = chunk.TrimEnd(' ', '\t');
        }

        return trimmed.Length > 0 ? trimmed : chunk;
    }
}
