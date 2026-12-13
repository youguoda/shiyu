using System.Globalization;
using System.Text;

namespace Shiyu.Core;

/// <summary>
/// The "HTML Format" clipboard flavour and its header: a prologue of byte
/// offsets followed by UTF-8 markup. Reading takes the fragment those offsets
/// name; writing rebuilds the header around a fragment.
///
/// In Core as pure text work so the offsets — the part that silently corrupts
/// pastes when wrong — are pinned by tests rather than by hope.
/// </summary>
public static class ClipboardHtml
{
    private const string Prologue = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\n"
        + "StartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
    private const string Before = "<html><body>\r\n<!--StartFragment-->";
    private const string After = "<!--EndFragment-->\r\n</body></html>";
    private static readonly int HeaderBytes = string.Format(CultureInfo.InvariantCulture, Prologue, 0, 0, 0, 0).Length;

    /// <summary>
    /// The fragment inside a CF_HTML payload, or the whole payload when no
    /// header names one. Inspect only header lines, not offset-like strings
    /// in the actual markup. A SourceURL can itself contain multibyte text.
    /// </summary>
    public static string ExtractFragment(byte[] payload)
    {
        return TryRange(payload, out var start, out var end)
            ? Encoding.UTF8.GetString(payload, start, end - start)
            : Encoding.UTF8.GetString(payload).TrimEnd('\0');
    }

    /// <summary>Builds a CF_HTML payload around a fragment, offsets honest by construction.</summary>
    public static string WrapFragment(string fragment)
    {
        // The wrapper is ASCII; all four offsets count UTF-8 bytes, excluding
        // the terminating NUL added by the platform writer.
        var start = HeaderBytes + Before.Length;
        var end = start + Encoding.UTF8.GetByteCount(fragment);
        var header = string.Format(CultureInfo.InvariantCulture, Prologue, HeaderBytes, end + After.Length, start, end);
        return string.Concat(header, Before, fragment, After);
    }

    private static bool TryRange(ReadOnlySpan<byte> bytes, out int start, out int end)
    {
        start = end = -1;
        var offset = bytes.StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var html = -1;
        while (offset < bytes.Length && (html < 0 || offset < html))
        {
            var rest = bytes[offset..];
            var length = rest.IndexOfAny((byte)'\r', (byte)'\n');
            if (length < 0) break;
            var line = rest[..length];
            var colon = line.IndexOf((byte)':');
            if (colon <= 0) break;
            var field = line[..colon];
            var value = line[(colon + 1)..].Trim((byte)' ');
            if (field.SequenceEqual("StartFragment"u8))
            {
                if (start >= 0 || !Offset(value, out start)) return false;
            }
            else if (field.SequenceEqual("EndFragment"u8))
            {
                if (end >= 0 || !Offset(value, out end)) return false;
            }
            else if (field.SequenceEqual("StartHTML"u8))
            {
                if (!value.SequenceEqual("-1"u8) && !Offset(value, out html)) return false;
            }
            else if (!field.SequenceEqual("Version"u8) && !field.SequenceEqual("EndHTML"u8)
                && !field.SequenceEqual("SourceURL"u8) && !field.SequenceEqual("StartSelection"u8)
                && !field.SequenceEqual("EndSelection"u8)) break;
            offset += length + (rest[length..].StartsWith("\r\n"u8) ? 2 : 1);
        }

        return start >= Math.Max(offset, html) && end >= start && end <= bytes.Length
            && Boundary(bytes, start) && Boundary(bytes, end);
    }

    private static bool Offset(ReadOnlySpan<byte> value, out int offset)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out offset)
            && value.Length <= 10 && !value.ContainsAnyExceptInRange((byte)'0', (byte)'9');

    private static bool Boundary(ReadOnlySpan<byte> bytes, int at)
        => at == bytes.Length || (bytes[at] & 0xc0) != 0x80;
}
