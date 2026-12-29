using System.Text.RegularExpressions;

namespace Shiyu.Core;

public enum EntrySubtype
{
    None,

    Link,

    Email,

    Color,

    LocalPath,

    UncPath,
}

/// <summary>
/// What a text entry <em>is</em>, so the list can show it more usefully — a
/// link looks clickable, a colour shows its swatch, a path is honest about
/// being a path.
///
/// Deliberately separate from <see cref="ContentClassifier"/>: that one asks
/// "should the translation badge interrupt the user?" and errs towards
/// silence; this one asks "what does this look like?" and errs towards
/// precision. Different questions, different thresholds — merged, a change to
/// either answer would quietly damage the other.
/// </summary>
public static partial class SubtypeClassifier
{
    [GeneratedRegex(@"^\s*https?://[^\s]+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Link { get; }

    // The local part is generous on purpose: dots, underscores, pluses,
    // minuses and percent-escapes are all legal, and the reference
    // implementation shipped a bug for exactly this reason.
    [GeneratedRegex(@"^\s*[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\s*$")]
    private static partial Regex Email { get; }

    [GeneratedRegex(@"^\s*[A-Za-z]:[\\/][^<>:""|?*]*\s*$")]
    private static partial Regex DrivePath { get; }

    [GeneratedRegex(@"^\s*\\{2}[^\\/\s]+[\\/][^\s]*\s*$")]
    private static partial Regex UncPath { get; }

    [GeneratedRegex(@"^\s*/(?:usr|etc|home|var|opt|tmp)/\S*\s*$")]
    private static partial Regex UnixPath { get; }

    public static EntrySubtype Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return EntrySubtype.None;
        }

        var trimmed = text.Trim();

        if (Link.IsMatch(trimmed))
        {
            return EntrySubtype.Link;
        }

        if (Email.IsMatch(trimmed))
        {
            return EntrySubtype.Email;
        }

        // The parser is the one grammar for colour notation: Detect says Color
        // exactly when SubtypeColor.TryParse succeeds, so a card never shows a
        // colour label without a swatch.
        if (SubtypeColor.TryParse(trimmed, out _))
        {
            return EntrySubtype.Color;
        }

        if (UncPath.IsMatch(trimmed))
        {
            return EntrySubtype.UncPath;
        }

        if (DrivePath.IsMatch(trimmed) || UnixPath.IsMatch(trimmed))
        {
            return EntrySubtype.LocalPath;
        }

        return EntrySubtype.None;
    }
}

/// <summary>A parsed colour from a colour-typed entry, in bytes the UI can use directly.</summary>
public readonly record struct SubtypeColor(byte R, byte G, byte B, byte A)
{
    /// <summary>
    /// Parses the colour notations <see cref="SubtypeClassifier"/> recognises:
    /// <c>#RGB</c>, <c>#RRGGBB</c>, and <c>rgb(...)</c>/<c>rgba(...)</c> with
    /// decimal channels 0–255 and an optional alpha in 0–1 (opaque when
    /// omitted). This is the single grammar for colour detection: malformed or
    /// out-of-range input returns false rather than guessing or throwing, and
    /// <see cref="SubtypeClassifier.Detect"/> reports
    /// <see cref="EntrySubtype.Color"/> exactly when this returns true.
    /// </summary>
    public static bool TryParse(string text, out SubtypeColor colour)
    {
        colour = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (trimmed.StartsWith('#'))
        {
            var digits = trimmed[1..];

            if (digits.Length == 3
                && TryHex(digits[..1], digits[1..2], digits[2..3], out var r, out var g, out var b))
            {
                // #RGB is shorthand for doubled digits.
                colour = new((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
                return true;
            }

            if (digits.Length == 6
                && TryHex(digits[..2], digits[2..4], digits[4..6], out var rr, out var gg, out var bb))
            {
                colour = new(rr, gg, bb, 255);
                return true;
            }

            return false;
        }

        // Validate the function shape before any slicing: "rgb,)" and friends
        // have no '(' at all and must fall through to false, not throw.
        var open = trimmed.IndexOf('(');
        if (open < 0 || trimmed[^1] != ')')
        {
            return false;
        }

        var name = trimmed[..open];
        if (!name.Equals("rgb", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("rgba", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = trimmed[(open + 1)..^1].Split(',');
        if (parts.Length is not (3 or 4)
            || !TryChannel(parts[0], out var red)
            || !TryChannel(parts[1], out var green)
            || !TryChannel(parts[2], out var blue))
        {
            return false;
        }

        byte alpha = 255;
        if (parts.Length == 4 && !TryAlpha(parts[3], out alpha))
        {
            return false;
        }

        colour = new(red, green, blue, alpha);
        return true;

        static bool TryHex(string rr, string gg, string bb, out byte r, out byte g, out byte b)
        {
            r = 0;
            g = 0;
            b = 0;

            return byte.TryParse(rr, System.Globalization.NumberStyles.AllowHexSpecifier,
                       System.Globalization.CultureInfo.InvariantCulture, out r)
                && byte.TryParse(gg, System.Globalization.NumberStyles.AllowHexSpecifier,
                       System.Globalization.CultureInfo.InvariantCulture, out g)
                && byte.TryParse(bb, System.Globalization.NumberStyles.AllowHexSpecifier,
                       System.Globalization.CultureInfo.InvariantCulture, out b);
        }

        static bool TryChannel(string part, out byte value)
            => byte.TryParse(part.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out value);

        static bool TryAlpha(string part, out byte alpha)
        {
            alpha = 255;
            if (!double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ratio)
                || double.IsNaN(ratio)
                || ratio is < 0 or > 1)
            {
                return false;
            }

            alpha = (byte)Math.Clamp(Math.Round(ratio * 255), 0, 255);
            return true;
        }
    }
}
