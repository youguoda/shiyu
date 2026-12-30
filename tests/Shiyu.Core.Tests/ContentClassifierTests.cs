using System.Diagnostics;
using System.Text.RegularExpressions;
using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

public class ContentClassifierTests
{
    [Theory]
    [InlineData("The quick brown fox jumps over the lazy dog.")]
    [InlineData("Could you send me the revised figures before Friday?")]
    [InlineData("Hello")]
    [InlineData("This release fixes a long-standing issue with clipboard history.")]
    public void English_prose_is_natural_language(string text)
        => Assert.Equal(ContentKind.NaturalLanguage, ContentClassifier.Classify(text));

    [Theory]
    [InlineData("const total = items.reduce((sum, item) => sum + item.price, 0);")]
    [InlineData("public void Dispose() { _connection.Dispose(); }")]
    [InlineData("def main():\n    print(\"hello\")")]
    [InlineData("import os")]
    [InlineData("if (x != y) { return false; }")]
    [InlineData("<div class=\"header\"></div>")]
    public void Code_is_not_offered_for_translation(string text)
        => Assert.Equal(ContentKind.Code, ContentClassifier.Classify(text));

    [Theory]
    [InlineData("https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats")]
    [InlineData("http://example.com")]
    [InlineData("www.example.com")]
    public void Urls_are_recognised(string text)
        => Assert.Equal(ContentKind.Url, ContentClassifier.Classify(text));

    [Theory]
    [InlineData(@"C:\Users\someone\Documents\report.docx")]
    [InlineData(@"\\fileserver\share\thing.txt")]
    [InlineData("./src/main.ts")]
    [InlineData("/usr/local/bin/dotnet")]
    public void File_paths_are_recognised(string text)
        => Assert.Equal(ContentKind.FilePath, ContentClassifier.Classify(text));

    [Theory]
    [InlineData("1234567890")]
    [InlineData("+86 138 0000 0000")]
    [InlineData("2026-09-22")]
    [InlineData("￥1,280.00")]
    public void Numbers_and_symbols_have_nothing_to_translate(string text)
        => Assert.Equal(ContentKind.Mechanical, ContentClassifier.Classify(text));

    [Theory]
    [InlineData("这是一段中文，没有翻译的必要。")]
    [InlineData("拾语")]
    [InlineData("把这段文字复制到剪贴板")]
    public void The_users_own_language_needs_no_badge(string text)
        => Assert.Equal(ContentKind.NativeLanguage, ContentClassifier.Classify(text));

    [Fact]
    public void Mostly_english_with_a_chinese_word_still_counts_as_readable_already()
    {
        // The point of the badge is helping with text the user cannot read.
        // Enough of their own language in it and they plainly can.
        Assert.Equal(
            ContentKind.NativeLanguage,
            ContentClassifier.Classify("请 review 一下这个 pull request"));
    }

    [Fact]
    public void Empty_and_whitespace_are_not_natural_language()
    {
        Assert.Equal(ContentKind.Mechanical, ContentClassifier.Classify(""));
        Assert.Equal(ContentKind.Mechanical, ContentClassifier.Classify("   \n\t "));
    }

    [Theory]
    [InlineData("The quick brown fox jumps over the lazy dog.", true)]
    [InlineData("const total = items.reduce((s, i) => s + i, 0);", false)]
    [InlineData("https://example.com", false)]
    [InlineData(@"C:\Users\someone\file.txt", false)]
    [InlineData("1234567890", false)]
    [InlineData("这是一段中文", false)]
    public void The_badge_appears_only_for_text_worth_translating(string text, bool expected)
        => Assert.Equal(expected, ContentClassifier.DeservesBadge(text));
}

/// <summary>
/// 10WH：<c>CodeSignal</c> 改用 <see cref="System.Text.RegularExpressions.RegexOptions.NonBacktracking"/>
/// 后，匹配结果必须与原回溯引擎完全一致，且超长的无空白词串/长文不再拖住 UI 线程。
/// 旧模式在 64–128 KB 的单 token 上约 1–6 s（Release 实测），新实现约 0.1–1 ms。
/// </summary>
public class CodeSignalNonBacktrackingTests
{
    /// <summary>
    /// 边界样例：词首/词尾、运算符、标签、调用、Unicode 字母与分隔符，以及大小写。
    /// 结论取自旧回溯正则，测试同时对照新旧两套引擎。
    /// </summary>
    public static TheoryData<string> BoundarySamples => new()
    {
        "return", "return;", "return the book to the library", "returning the book", "xreturn", "returnx",
        "_return", "return_", "RETURN", "Return", "return\n", "re turn",
        "function", "function call", "functional programming", "def main():", "define",
        "class", "classic", "import", "important", "public", "publicly", "void", "avoid", "const", "constant",
        "a => b", "a -> b", "std::vector", "a == b", "a != b", "a && b", "a || b", "a += b", "= >", "!=",
        "</div>", "</d>", "</>", "</ >", "<//>", "</a_b>", "</a b>", "</div >", "<div>", "</é>", "</中>", "</1>",
        "foo()", "foo ()", "foo( )", "foo()x", "_foo()", "1foo()", "foo(", "foo)", "()", "a()()", "é()", "中()",
        "returné", "éreturné", "é return é", "return\u0301", "return中", "中return", "return\u0E01", "\u0E01return\u0E01",
        "please return the book", "This is a function of time.", "The class starts at noon.",
        "import the data", "public transport is late", "avoid the void", "constant change",
        "Let us define the terms.", "The important thing is to return it.",
        "hello@example.com", "The quick brown fox jumps over the lazy dog.",
    };

    [Theory]
    [MemberData(nameof(BoundarySamples))]
    public void NonBacktracking_matches_the_same_strings_as_the_backtracking_engine(string text)
    {
        var backtracking = new Regex(ContentClassifier.CodeSignalPattern);
        Assert.Equal(backtracking.IsMatch(text), ContentClassifier.CodeSignal.IsMatch(text));
    }

    [Fact]
    public void NonBacktracking_and_backtracking_agree_on_a_deterministic_fuzz_set()
    {
        var backtracking = new Regex(ContentClassifier.CodeSignalPattern);
        const string alphabet = "abcdeefilmnoprstuvwxyz0123456789_<>/=:-!&|+() \n\t\u0301é中\u0E01\u00A0";
        var random = new Random(20261230);
        for (var i = 0; i < 4000; i++)
        {
            var length = random.Next(0, 40);
            var chars = new char[length];
            for (var j = 0; j < length; j++)
            {
                chars[j] = alphabet[random.Next(alphabet.Length)];
            }

            var text = new string(chars);
            Assert.Equal(backtracking.IsMatch(text), ContentClassifier.CodeSignal.IsMatch(text));
        }
    }

    [Fact]
    public void An_unbroken_word_run_is_classified_in_linear_time()
    {
        // 无空白的长词串（单个巨型 token，或泰语/老挝语等无词间空格的文字）
        // 是旧 `\w+\(\)` 交替的回溯最坏情形：64 KB 在旧实现上约 1.2 s，
        // 128 KB 约 6 s（平方增长）。NonBacktracking 下约为毫秒级。
        var token = new string('a', 64 * 1024);
        var stopwatch = Stopwatch.StartNew();
        var kind = ContentClassifier.Classify(token);
        stopwatch.Stop();

        Assert.Equal(ContentKind.NaturalLanguage, kind);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 500,
            $"classifying a 64 KB unbroken word run took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void A_wordless_script_is_classified_in_linear_time()
    {
        // 泰文字母是 Unicode 字母、不是汉字/假名/谚文，会一路走到 CodeSignal。
        // 32 KB 在旧实现上约 1.05 s，NonBacktracking 下不到 1 ms。
        var thai = new string('\u0E01', 32 * 1024);
        var stopwatch = Stopwatch.StartNew();
        var kind = ContentClassifier.Classify(thai);
        stopwatch.Stop();

        Assert.Equal(ContentKind.NaturalLanguage, kind);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 500,
            $"classifying a 32 KB wordless script took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Large_prose_stays_natural_language_and_finishes_within_budget()
    {
        // 1 MB 普通拉丁文：旧实现约 420 ms（5 MB 约 2.1 s），新实现约 7 ms。
        // 上界故意放得很宽（CI 抖动），只为拦住退回回溯引擎量级的回归。
        var builder = new System.Text.StringBuilder(1024 * 1024 + 256);
        while (builder.Length < 1024 * 1024)
        {
            builder.Append("The quick brown fox jumps over the lazy dog near the river bank. ");
        }

        var text = builder.ToString(0, 1024 * 1024);
        var stopwatch = Stopwatch.StartNew();
        var kind = ContentClassifier.Classify(text);
        stopwatch.Stop();

        Assert.Equal(ContentKind.NaturalLanguage, kind);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 1500,
            $"classifying 1 MB of prose took {stopwatch.ElapsedMilliseconds} ms");
    }
}

public class BadgeDoesNotAffectRecordingTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Everything_is_recorded_whatever_the_classifier_thinks_of_it()
    {
        using var database = new TempDatabase();
        var clipboard = new FakeClipboardMonitor();
        using var store = EntryStore.Open(database.FilePath);
        using var pipeline = new ClipboardPipeline(
            clipboard, store, new TestClock(Noon), new ExclusionPolicy());

        // Every one of these is filtered out of the badge. Not one of them may
        // be filtered out of the history: a gap the user cannot explain is far
        // worse than a badge that did not appear.
        var filtered = new[]
        {
            "const x = 1;",
            "https://example.com",
            @"C:\Users\someone\file.txt",
            "1234567890",
            "这是一段中文",
        };

        foreach (var text in filtered)
        {
            Assert.False(ContentClassifier.DeservesBadge(text));
            clipboard.Emit(text);
        }

        Assert.Equal(filtered.Length, store.Count());
    }
}

public class BadgeOfferTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    private static (FakeClipboardMonitor Clipboard, EntryStore Store, ClipboardPipeline Pipeline, List<string> Offers)
        Build(TempDatabase database, ExclusionPolicy exclusions)
    {
        var clipboard = new FakeClipboardMonitor();
        var store = EntryStore.Open(database.FilePath);
        var pipeline = new ClipboardPipeline(clipboard, store, new TestClock(Noon), exclusions);
        var offers = new List<string>();
        pipeline.BadgeDeserved += (text, _) => offers.Add(text);
        return (clipboard, store, pipeline, offers);
    }

    [Fact]
    public void The_offer_uses_the_current_copy_source_even_when_a_duplicate_reuses_an_older_row()
    {
        using var database = new TempDatabase();
        var (clipboard, store, pipeline, _) = Build(database, new ExclusionPolicy());
        using var data = store;
        using var recorder = pipeline;
        var apps = new List<string?>();
        pipeline.BadgeDeserved += (_, app) => apps.Add(app);
        const string text = "Could you send me the revised figures before Friday?";
        clipboard.Emit(text, "first");
        clipboard.Emit(text, "second");
        Assert.Equal(["first", "second"], apps);
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void English_prose_offers_a_badge()
    {
        using var database = new TempDatabase();
        var (clipboard, store, pipeline, offers) = Build(database, new ExclusionPolicy());
        using var _ = store;
        using var __ = pipeline;

        clipboard.Emit("Could you send me the revised figures before Friday?");

        Assert.Single(offers);
    }

    [Fact]
    public void With_the_badge_switched_off_the_copy_is_recorded_and_offers_nothing()
    {
        // 「翻译徽标」关着（用户需求 2026-10-13，默认关）：外语照样入册，只是不弹「译」。
        using var database = new TempDatabase();
        var (clipboard, store, pipeline, offers) = Build(database, new ExclusionPolicy());
        using var _ = store;
        using var __ = pipeline;
        pipeline.OfferBadges = false;

        clipboard.Emit("Could you send me the revised figures before Friday?");
        clipboard.Emit("Could you send me the revised figures before Friday?");

        Assert.Empty(offers);
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void Switching_the_badge_back_on_takes_effect_from_the_next_copy()
    {
        using var database = new TempDatabase();
        var (clipboard, store, pipeline, offers) = Build(database, new ExclusionPolicy());
        using var _ = store;
        using var __ = pipeline;

        pipeline.OfferBadges = false;
        clipboard.Emit("The first sentence nobody is offered a badge for.");
        pipeline.OfferBadges = true;
        clipboard.Emit("The second sentence arrives after the switch went on.");

        Assert.Equal(["The second sentence arrives after the switch went on."], offers);
    }

    [Fact]
    public void Excluded_content_never_reaches_the_badge_either()
    {
        using var database = new TempDatabase();
        var exclusions = new ExclusionPolicy([ExclusionRule.ForSourceApp("KeePassXC")]);
        var (clipboard, store, pipeline, offers) = Build(database, exclusions);
        using var _ = store;
        using var __ = pipeline;

        // Both routes out of the history must also be routes out of the badge:
        // a badge hovering over a just-copied password would be the exact
        // opposite of what exclusion is for.
        clipboard.EmitExcluded("a perfectly translatable English sentence here");
        clipboard.Emit("another translatable English sentence", sourceApp: "KeePassXC");

        Assert.Empty(offers);
        Assert.Equal(0, store.Count());
    }

    [Fact]
    public void Filtered_content_is_recorded_but_offers_nothing()
    {
        using var database = new TempDatabase();
        var (clipboard, store, pipeline, offers) = Build(database, new ExclusionPolicy());
        using var _ = store;
        using var __ = pipeline;

        clipboard.Emit("const x = 1;");

        Assert.Empty(offers);
        Assert.Equal(1, store.Count());
    }
}
