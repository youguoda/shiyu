using System.Text;

namespace Shiyu.Core;

/// <summary>逐句对照里的一对：一句原文与配给它的那部分译文。</summary>
public sealed record SentencePair(string Original, string Translated);

/// <summary>
/// 逐句对照：把原文与译文在本地对齐的纯函数。
///
/// 刻意不让 LLM 输出对齐结构——那意味着一次非流式往返与一种只有部分
/// 后端遵守的输出格式；本地切分配对对任何后端成立，也接得住还在流式
/// 半途的译文。切分按句末标点（换行也是句界），数量相等一一配对，不齐
/// 时把多的一侧按比例并拢（Glossy merge_meanings 的思路）：逐句对照是
/// 阅读辅助，不是翻译研究工具，比例近似足够诚实。
/// </summary>
public static class SentenceAlign
{
    public static IReadOnlyList<SentencePair> Pair(string original, string translated)
    {
        var left = Split(original);
        var right = Split(translated);

        if (left.Count == 0 || right.Count == 0)
        {
            return [];
        }

        // 数量向少的一侧看齐：多的一侧被按比例切成同等份数。
        var count = Math.Min(left.Count, right.Count);
        var leftChunks = Partition(left, count);
        var rightChunks = Partition(right, count);

        return leftChunks.Zip(rightChunks, (o, t) => new SentencePair(o, t)).ToList();
    }

    /// <summary>
    /// 把 n 段并成 count 份：第 i 份覆盖原下标 [i·n/count, (i+1)·n/count)。
    /// 整数算术让边界确定可测，n == count 时原样返回。
    /// </summary>
    private static IReadOnlyList<string> Partition(IReadOnlyList<string> segments, int count)
    {
        if (segments.Count == count)
        {
            return segments;
        }

        var chunks = new string[count];
        for (var i = 0; i < count; i++)
        {
            var start = (int)((long)i * segments.Count / count);
            var end = (int)((long)(i + 1) * segments.Count / count);
            chunks[i] = Join(segments, start, end);
        }

        return chunks;
    }

    /// <summary>并拢片段：前一片以 CJK 字符收尾就不补空格（全角标点自足了）。</summary>
    private static string Join(IReadOnlyList<string> parts, int start, int end)
    {
        if (end == start + 1)
        {
            return parts[start];
        }

        var builder = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            if (i > start && !EndsWithCjk(parts[i - 1]))
            {
                builder.Append(' ');
            }

            builder.Append(parts[i]);
        }

        return builder.ToString();
    }

    private static bool EndsWithCjk(string text) => TextBoundaries.IsUnspaced(TextBoundaries.Last(text))
        || text[^1] is >= '\uAC00' and <= '\uD7A3';

    /// <summary>按句末标点与换行切分；末尾无标点的剩余文本自成一段。</summary>
    private static IReadOnlyList<string> Split(string text)
    {
        var segments = new List<string>();
        var start = 0;
        foreach (var end in TextBoundaries.SentenceEnds(text))
        {
            var segment = text.AsSpan(start, end - start).Trim();
            if (!segment.IsEmpty) segments.Add(segment.ToString());
            start = end;
        }
        return segments;
    }
}
