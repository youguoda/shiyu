namespace Shiyu.Core;

/// <summary>Display only. Clipboard actions and editors keep the full original.</summary>
public static class ListPreview
{
    public static string Bar(string text) => OneLine(text, 500);
    public static string History(string text) => OneLine(text, 300);

    private static string OneLine(string text, int limit)
    {
        var source = text.AsSpan();
        if (source.Length <= limit && !source.ContainsAny('\r', '\n', '\t')) return text.Trim();

        // Normalize only as far as the first extra character. Splitting and
        // rejoining an entire pasted table can allocate megabytes per row.
        Span<char> preview = stackalloc char[limit + 1];
        var written = 0;
        foreach (var range in source.SplitAny("\r\n\t"))
        {
            var part = source[range].Trim();
            if (part.IsEmpty) continue;
            if (written > 0) preview[written++] = ' ';
            var count = Math.Min(part.Length, preview.Length - written);
            part[..count].CopyTo(preview[written..]);
            written += count;
            if (written <= limit) continue;

            if (char.IsSurrogatePair(preview[limit - 1], preview[limit])) limit--;
            preview[limit] = '…';
            return new string(preview[..(limit + 1)]);
        }
        return new string(preview[..written]);
    }
}
