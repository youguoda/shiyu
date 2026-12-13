using System.Globalization;
using System.Text;

namespace Shiyu.Core;

/// <summary>共享字符边界；语种权重、分块优先级和合并时的空白规则由调用方决定。</summary>
internal static class TextBoundaries
{
    internal static bool IsHan(Rune rune) => rune.Value is
        (>= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
        or >= 0x20000 and <= 0x2A6DF or >= 0x2A700 and <= 0x2EE5F
        or >= 0x2F800 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F) && Rune.IsLetter(rune);

    internal static bool IsLatinLetter(Rune rune) => Rune.IsLetter(rune) && rune.Value is
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0xC0 and <= 0x24F or >= 0x1E00 and <= 0x1EFF;

    internal static bool HasReadableText(string piece)
    {
        foreach (var rune in piece.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(rune) && Rune.GetUnicodeCategory(rune) is not
                (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.NonSpacingMark))
                return true;
        }
        return false;
    }

    internal static Rune First(string text)
    {
        Rune.DecodeFromUtf16(text, out var first, out _);
        return first;
    }

    internal static Rune Last(string text)
    {
        Rune.DecodeLastFromUtf16(text, out var last, out _);
        return last;
    }

    internal static bool IsUnspaced(Rune rune) => IsHan(rune)
        || rune.Value is >= 0x3000 and <= 0x30FF or >= 0xFF00 and <= 0xFFEF;

    internal static bool IsLineBreak(char c) => c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';
    internal static bool IsEnder(char c) => c is '.' or '!' or '?' or '。' or '！' or '？' or '…';
    internal static bool IsCloser(char c) => c is '"' or '\'' or '”' or '’' or '」' or '』' or '》'
        or '〉' or '）' or ')' or ']' or '】';

    // Both the display and the sentence pairs own the entire closing cluster.
    // Return the original offsets rather than normalizing malformed UTF-16.
    internal static IEnumerable<int> SentenceEnds(string text)
    {
        var last = 0;
        for (int i = 0; i < text.Length;)
        {
            var c = text[i++];
            if (IsLineBreak(c))
            {
                if (c == '\r' && i < text.Length && text[i] == '\n') i++;
                last = i;
                yield return last;
                continue;
            }
            if (!IsEnder(c)) continue;
            if (c == '.' && i > 1 && i < text.Length
                && char.IsLetterOrDigit(text[i - 2]) && char.IsLetterOrDigit(text[i])) continue;

            i += StringInfo.GetNextTextElementLength(text, i - 1) - 1;
            while (i < text.Length && (IsEnder(text[i]) || IsCloser(text[i])))
                i += StringInfo.GetNextTextElementLength(text, i);
            last = i;
            yield return last;
        }
        if (last < text.Length) yield return text.Length;
    }

    // Called only when the remaining text exceeds the budget (at least two
    // UTF-16 units). Bounded lookahead avoids rescanning a gigantic cluster.
    internal static int Fit(string text, int start, int budget)
    {
        var limit = start + budget;
        var sample = text.AsSpan(0, limit + Math.Min(2, text.Length - limit));
        var end = start;
        while (end < limit)
        {
            var next = end + StringInfo.GetNextTextElementLength(sample[end..]);
            if (next > limit) break;
            end = next;
        }
        if (end > start) return end;
        // A single grapheme larger than the entire budget must still progress.
        return char.IsSurrogatePair(text, limit - 1) ? limit - 1 : limit;
    }
}
