using System.Text;
using System.Text.RegularExpressions;

namespace Shiyu.Core;

public enum ContentKind
{
    /// <summary>Prose in a language the user may want translated.</summary>
    NaturalLanguage,

    Code,
    Url,
    FilePath,

    /// <summary>Digits, punctuation, identifiers — nothing to translate.</summary>
    Mechanical,

    /// <summary>Prose already in the user's own language.</summary>
    NativeLanguage,
}

/// <summary>
/// Decides what a piece of copied text is, well enough to know whether offering
/// a translation would help or merely interrupt.
///
/// Statistics over characters, not a model: this runs on every single copy, and
/// a badge that costs hundreds of milliseconds to decide has already failed.
///
/// The rules err towards silence. A badge that fails to appear costs one press
/// of the escape hatch hotkey; a badge that appears over code, paths and
/// numbers all day makes the whole tool feel like something to switch off.
/// </summary>
public static partial class ContentClassifier
{
    /// <summary>
    /// Enough CJK and the text is the user's own language. The threshold is
    /// low on purpose: an English sentence with one Chinese word in it is
    /// still, for this user, something they can already read.
    /// </summary>
    private const double NativeScriptShare = 0.15;

    /// <summary>
    /// Punctuation this dense stops being prose. Ordinary English writing sits
    /// far below it even with quotes and parentheses.
    /// </summary>
    private const double CodePunctuationShare = 0.08;

    [GeneratedRegex(@"^\s*[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase)]
    private static partial Regex SchemeUrl { get; }

    [GeneratedRegex(@"^\s*www\.\S+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BareWww { get; }

    [GeneratedRegex(@"^\s*(?:[a-z]:[\\/]|\\\\[^\\]|\.{1,2}[\\/]|/(?:usr|etc|home|var|opt|tmp)/)",
        RegexOptions.IgnoreCase)]
    private static partial Regex PathLike { get; }

    /// <summary>
    /// The <see cref="CodeSignal"/> pattern, named so tests can pin that the
    /// non-backtracking matcher accepts exactly the same strings as the
    /// backtracking engine did.
    /// </summary>
    internal const string CodeSignalPattern =
        @"=>|->|::|==|!=|&&|\|\||\+=|\breturn\b|\bfunction\b|\bconst\b|\bdef\b|\bclass\b|\bimport\b|\bpublic\b|\bvoid\b|</\w+>|\w+\(\)";

    /// <summary>
    /// Operators that essentially never occur in prose.
    ///
    /// NonBacktracking is load-bearing, not a micro-optimisation: this runs on
    /// the UI thread for every copied text when the translation badge is on.
    /// The backtracking engine is quadratic on a long run of word characters
    /// with no whitespace (a 128 KB run takes ~4 s in Release, 64 KB ~1 s),
    /// which is what a wordless script (Thai, Lao…) or one huge token looks
    /// like; the DFA is linear. It supports everything this pattern uses
    /// (<c>\b</c>, <c>\w</c>, classes, alternation); no lookaround or
    /// backreference is involved. Tests pin equivalence with the old engine.
    /// </summary>
    [GeneratedRegex(CodeSignalPattern, RegexOptions.NonBacktracking)]
    internal static partial Regex CodeSignal { get; }

    /// <summary>
    /// The path shape on its own, so other filters (划词的过滤链, 票 37) can
    /// reject paths without buying into the whole classification.
    /// </summary>
    public static bool LooksLikeFilePath(string text)
        => PathLike.IsMatch(text.Trim());

    public static ContentKind Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ContentKind.Mechanical;
        }

        var trimmed = text.Trim();

        if (SchemeUrl.IsMatch(trimmed) || BareWww.IsMatch(trimmed))
        {
            return ContentKind.Url;
        }

        if (PathLike.IsMatch(trimmed))
        {
            return ContentKind.FilePath;
        }

        // Unicode-aware on purpose: Chinese characters are letters. Testing for
        // A-Za-z here would classify every Chinese sentence as a bare number.
        var letters = 0;
        var punctuation = 0;
        var cjk = 0;
        var counted = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            if (Rune.IsLetter(rune)) letters++;
            else if (!IsProsePunctuation(rune.Value)) punctuation++;
            if (Rune.IsPunctuation(rune)) continue;
            counted++;
            if (TextBoundaries.IsHan(rune) || rune.Value is >= '぀' and <= 'ヿ' or >= '가' and <= '힯')
                cjk++;
        }
        if (letters == 0)
        {
            return ContentKind.Mechanical;
        }

        if ((double)cjk / counted >= NativeScriptShare)
        {
            return ContentKind.NativeLanguage;
        }

        if ((double)punctuation / (letters + punctuation) >= CodePunctuationShare || LooksLikeCode(trimmed))
        {
            return ContentKind.Code;
        }

        return ContentKind.NaturalLanguage;
    }

    private static bool LooksLikeCode(string text)
    {
        if (CodeSignal.IsMatch(text))
        {
            return true;
        }

        // A line ending in a brace or semicolon is a statement, not a sentence.
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var end = line.TrimEnd();
            if (!end.IsEmpty && end[^1] is ';' or '{' or '}')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Punctuation that belongs in a sentence and says nothing about code.</summary>
    private static bool IsProsePunctuation(int character)
        => character is '.' or ',' or '!' or '?' or '\'' or '"' or ';' or ':' or '-' or '—' or '…';

    /// <summary>
    /// Whether a badge should be offered. Only prose the user likely cannot
    /// already read qualifies.
    ///
    /// This decides the badge and nothing else. Recording happens regardless:
    /// a history with holes in it, for reasons the user can neither see nor
    /// explain, is a worse failure than a badge that stayed quiet.
    /// </summary>
    public static bool DeservesBadge(string text)
        => Classify(text) == ContentKind.NaturalLanguage;

}
