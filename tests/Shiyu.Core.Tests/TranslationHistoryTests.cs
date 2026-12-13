using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

/// <summary>
/// Translations become first-class entries that keep their relationship and
/// their honesty: linked to the original, marked as ours, gated by the same
/// exclusion rules, and — the standing rule — only what the user selected
/// ever leaves the machine.
/// </summary>
public class TranslationHistoryTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeModel : IStreamingModel
    {
        public List<ModelRequest> Requests { get; } = [];

        public Func<string, string> Reply { get; set; } = text => "【译】" + text;

        public async IAsyncEnumerable<string> StreamAsync(
            ModelRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return Reply(request.UserContent);
        }
    }

    private sealed class FailingModel : IStreamingModel
    {
        public async IAsyncEnumerable<string> StreamAsync(
            ModelRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
        {
            await Task.Yield();
            throw new TranslationFailedException("后端无法连接");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class Bench : IDisposable
    {
        public TempDatabase Database { get; } = new();
        public EntryStore Store { get; }
        public FakeClipboardMonitor Monitor { get; } = new();
        public ClipboardPipeline Pipeline { get; }

        public Bench(ExclusionPolicy? policy = null)
        {
            Store = EntryStore.Open(Database.FilePath);
            Pipeline = new ClipboardPipeline(Monitor, Store, new TestClock(Noon), policy ?? new ExclusionPolicy());
        }

        public void Dispose()
        {
            Store.Dispose();
            Database.Dispose();
        }
    }

    [Fact]
    public void Saving_a_pair_finds_the_latest_text_source_beyond_the_first_200_and_ignores_a_pinned_duplicate()
    {
        using var bench = new Bench();
        var pinned = bench.Store.Append("source", "notes", Noon.AddDays(-3));
        bench.Store.SetPinned(pinned.Id, true);
        var latest = bench.Store.Append("source", "editor", Noon.AddDays(-2));
        bench.Store.AppendMany(Enumerable.Range(0, 210).Select(i => new NewEntry($"more {i}", "notes", Noon.AddHours(-1))));
        bench.Store.AppendImage("source", [1], "missing.png", "test", Noon.AddMinutes(-1));

        Assert.Equal(TranslationSave.Saved, bench.Pipeline.KeepTranslation("source", "answer"));
        Assert.Equal(latest.Id, bench.Store.MostRecent()!.TranslatedFrom);
        Assert.Equal(TranslationSave.AlreadyPresent, bench.Pipeline.KeepTranslation("source", "answer"));
        Assert.Single(bench.Store.Search("answer", 10));
    }

    [Theory]
    [InlineData("blocked input", "ordinary", "answer")]
    [InlineData("input", "excluded-app", "answer")]
    [InlineData("input", "ordinary", "blocked answer")]
    public void Keeping_a_pair_rechecks_both_sides_against_current_rules(string original, string source, string translated)
    {
        using var bench = new Bench();
        bench.Store.Append(original, source, Noon);
        bench.Pipeline.UseExclusions(new ExclusionPolicy(
            [ExclusionRule.ForContentPattern("^blocked"), ExclusionRule.ForSourceApp("excluded-app")]));
        Assert.Equal(TranslationSave.Excluded, bench.Pipeline.KeepTranslation(original, translated));
        Assert.Equal(1, bench.Store.Count());
    }

    [Fact]
    public void An_unrecorded_selection_can_be_saved_without_inventing_a_source()
    {
        using var bench = new Bench();
        Assert.Equal(TranslationSave.Saved, bench.Pipeline.KeepTranslation("from the screen", "answer"));
        Assert.Null(Assert.Single(bench.Store.Recent(5)).TranslatedFrom);
    }

    [Fact]
    public void A_kept_translation_is_a_linked_entry()
    {
        using var bench = new Bench();
        var original = bench.Store.Append("hello world", "ZCode", Noon);

        bench.Pipeline.RecordTranslation("你好，世界", original.Id);

        var saved = bench.Store.Recent(limit: 5).Single(entry => entry.Text == "你好，世界");
        Assert.Equal(original.Id, saved.TranslatedFrom);
        Assert.Equal("Shiyu", saved.SourceApp);
    }

    [Fact]
    public void Deleting_the_original_keeps_the_translation_but_unlinks_it()
    {
        using var bench = new Bench();
        var original = bench.Store.Append("hello", "ZCode", Noon);
        bench.Pipeline.RecordTranslation("你好", original.Id);
        var translationId = bench.Store.Recent(limit: 5).Single(entry => entry.Text == "你好").Id;

        bench.Store.Delete(original.Id);

        var survivor = bench.Store.Get(translationId);
        Assert.NotNull(survivor);
        Assert.Equal("你好", survivor!.Text);
        Assert.Null(survivor.TranslatedFrom);
    }

    [Fact]
    public void A_translation_blocked_by_an_exclusion_rule_never_lands()
    {
        using var bench = new Bench(new ExclusionPolicy(
            [new ExclusionRule(ExclusionRuleKind.ContentPattern, "sekrit")]));
        var original = bench.Store.Append("safe text", "ZCode", Noon);

        var kept = bench.Pipeline.RecordTranslation("the sekrit answer", original.Id);

        Assert.False(kept);
        Assert.DoesNotContain(bench.Store.Recent(limit: 10), entry => entry.Text.Contains("sekrit"));
    }

    [Fact]
    public async Task The_batch_sends_exactly_the_selected_entries_and_nothing_else()
    {
        using var bench = new Bench();
        var alpha = bench.Store.Append("alpha text", "ZCode", Noon);
        var beta = bench.Store.Append("beta text", "ZCode", Noon.AddMinutes(1));
        bench.Store.Append("not selected", "ZCode", Noon.AddMinutes(2));

        var model = new FakeModel();
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "中文");
        var result = await batch.RunAsync([alpha.Id, beta.Id]);

        Assert.Equal(2, result.Translated);
        Assert.Equal(2, batch.SentRequests.Count);
        Assert.Equal("alpha text", batch.SentRequests[0].UserContent);
        Assert.Equal("beta text", batch.SentRequests[1].UserContent);
        Assert.All(batch.SentRequests, request => Assert.DoesNotContain("not selected", request.UserContent));

        // 全部成功就没有"原因"可报。
        Assert.Null(result.FailureReason);
    }

    [Fact]
    public async Task Excluded_and_already_translated_entries_are_skipped_unsent()
    {
        using var bench = new Bench(new ExclusionPolicy(
            [new ExclusionRule(ExclusionRuleKind.ContentPattern, "^secret")]));
        var clean = bench.Store.Append("clean text", "ZCode", Noon);
        var secret = bench.Store.Append("secret stuff", "ZCode", Noon.AddMinutes(1));
        var original = bench.Store.Append("to be translated", "ZCode", Noon.AddMinutes(2));
        bench.Pipeline.RecordTranslation("会被跳过的译文", original.Id);
        var alreadyTranslation = bench.Store.Recent(limit: 5).Single(entry => entry.Text == "会被跳过的译文");

        var model = new FakeModel();
        var batch = new TranslationBatch(bench.Store, bench.Pipeline,
            new ExclusionPolicy([new ExclusionRule(ExclusionRuleKind.ContentPattern, "^secret")]), model, "中文");
        var result = await batch.RunAsync([clean.Id, secret.Id, alreadyTranslation.Id]);

        Assert.Equal(1, result.Translated);
        Assert.Equal(2, result.Skipped);

        // Only the clean entry was sent: exclusion decided before sending,
        // and a translation of a translation was never asked for.
        Assert.Single(batch.SentRequests);
        Assert.Equal("clean text", batch.SentRequests[0].UserContent);
    }

    [Fact]
    public async Task A_dead_backend_fails_the_item_without_killing_the_batch()
    {
        using var bench = new Bench();
        var first = bench.Store.Append("one", "ZCode", Noon);
        var second = bench.Store.Append("two", "ZCode", Noon.AddMinutes(1));

        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(),
            new FailingModel(), "中文");
        var result = await batch.RunAsync([first.Id, second.Id]);

        Assert.Equal(0, result.Translated);
        Assert.Equal(2, result.Failed);
        Assert.Equal(2, bench.Store.Count());

        // 报告带上第一条失败的人话原因（票 08）：光说"失败 2 条"是死胡同。
        Assert.Equal("后端无法连接", result.FailureReason);
    }

    [Fact]
    public async Task A_deleted_original_cannot_receive_a_late_batch_result()
    {
        using var bench = new Bench();
        var entry = bench.Store.Append("original", "fixture", Noon);
        var model = new FakeModel { Reply = _ => { bench.Store.Delete(entry.Id); return "late"; } };
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "Chinese");
        var result = await batch.RunAsync([entry.Id]);
        Assert.Equal(0, bench.Store.Count());
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    public async Task A_reviewed_batch_keeps_order_and_reports_only_failed_sources_for_retry()
    {
        using var bench = new Bench();
        var settings = new AppSettings();
        var a = bench.Store.Append("ok", "test", Noon);
        var b = bench.Store.Append("fail", "test", Noon);
        var c = bench.Store.Append("empty", "test", Noon);
        var plan = HistoryAiPlan.Create(settings, null, [c, a, b]);
        var model = new FakeModel { Reply = text => text switch
        {
            "ok" => "done",
            "empty" => " ",
            _ => throw new TranslationFailedException("fixture"),
        }};
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "Chinese");
        var result = await batch.RunReviewedAsync(plan, () => settings);
        Assert.Equal(["empty", "ok", "fail"], model.Requests.Select(request => request.UserContent));
        Assert.Equal(1, result.Translated);
        Assert.Equal(2, result.Failed);
        Assert.Equal([c.Id, b.Id], batch.FailedIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changing_destination_or_exclusions_while_streaming_blocks_the_write_and_next_send(bool changeTarget)
    {
        using var bench = new Bench();
        var settings = new AppSettings();
        var a = bench.Store.Append("one", "test", Noon);
        var b = bench.Store.Append("two", "test", Noon);
        var plan = HistoryAiPlan.Create(settings, null, [a, b]);
        var model = new FakeModel { Reply = _ =>
        {
            settings = changeTarget ? settings with { BackendModel = "other" }
                : settings with { ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.SourceApp, "test")] };
            return "late";
        }};
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "Chinese");
        var result = await batch.RunReviewedAsync(plan, () => settings);
        Assert.Single(model.Requests);
        Assert.Equal(2, result.Skipped);
        Assert.Empty(batch.FailedIds);
        Assert.Equal(2, bench.Store.Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{raw server text")]
    [InlineData("""{"choices":[{"delta":{"content":false}}]}""")]
    [InlineData("""{"error":{"message":"raw server text"}}""")]
    [InlineData("""{"choices":[{"finish_reason":"length"}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"content_filter"}]}""")]
    public async Task A_partial_model_stream_cannot_be_filed_as_a_complete_translation(string last)
    {
        using var bench = new Bench();
        var original = bench.Store.Append("translate me", "test", Noon);
        const string piece = """{"choices":[{"delta":{"content":"half"}}]}""";
        var handler = new ScriptedHandler(_ => last.Length == 0
            ? BackendTransport.Stream(piece) : BackendTransport.Stream(piece, last, "[DONE]"));
        using var http = new HttpClient(handler);
        using var backend = new OpenAiCompatibleBackend(BackendTransport.Configured(), http);
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), backend, "Chinese");
        var result = await batch.RunAsync([original.Id]);
        Assert.Equal(1, result.Failed);
        Assert.Equal([original.Id], batch.FailedIds);
        Assert.Equal(1, bench.Store.Count());
        Assert.DoesNotContain("raw server text", result.FailureReason);
    }

    [Fact]
    public async Task Explicit_stop_is_a_valid_completion_even_if_stream_ends_without_done()
    {
        using var bench = new Bench();
        var original = bench.Store.Append("translate me", "test", Noon);
        using var http = new HttpClient(new ScriptedHandler(_ =>
            BackendTransport.Stream("""{"choices":[{"delta":{"content":"complete"},"finish_reason":"stop"}]}""")));
        using var backend = new OpenAiCompatibleBackend(BackendTransport.Configured(), http);
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), backend, "Chinese");
        var result = await batch.RunAsync([original.Id]);
        Assert.Equal(1, result.Translated);
        Assert.Empty(batch.FailedIds);
    }

    [Fact]
    public async Task The_batch_stops_using_a_revoked_provider_while_an_answer_is_in_flight()
    {
        using var bench = new Bench();
        var settings = new AppSettings { BackendBaseUrl = "https://fixture.invalid", BackendModel = "test" }.WithApiKey("synthetic");
        var a = bench.Store.Append("first", "test", Noon);
        var b = bench.Store.Append("next", "test", Noon);
        var plan = HistoryAiPlan.Create(settings, null, [a, b]);
        var model = new FakeModel { Reply = _ =>
        {
            settings = new AppSettings { BackendBaseUrl = "https://fixture.invalid", BackendModel = "test" };
            return "late";
        }};
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "Chinese");
        var result = await batch.RunReviewedAsync(plan, () => settings);
        Assert.Single(model.Requests);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(2, bench.Store.Count());
    }

    [Fact]
    public async Task Cancelling_a_batch_discards_the_item_still_in_flight_even_if_the_model_returns()
    {
        using var bench = new Bench();
        using var cancel = new CancellationTokenSource();
        var a = bench.Store.Append("first", "test", Noon);
        var b = bench.Store.Append("second", "test", Noon);
        var c = bench.Store.Append("third", "test", Noon);
        var model = new FakeModel
        {
            Reply = text =>
            {
                if (text == "second") cancel.Cancel();
                return "answer: " + text;
            },
        };
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "中文");
        var result = await batch.RunAsync([a.Id, b.Id, c.Id], cancellation: cancel.Token);

        Assert.Equal(1, result.Translated);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(a.Id, Assert.Single(bench.Store.Recent(10), entry => entry.TranslatedFrom is not null).TranslatedFrom);
    }

    [Fact]
    public async Task Stopping_a_batch_while_the_transport_closes_does_not_count_as_a_failed_item()
    {
        using var bench = new Bench();
        using var stop = new CancellationTokenSource();
        var item = bench.Store.Append("input", "test", Noon);
        var model = new FakeModel
        {
            Reply = _ =>
            {
                stop.Cancel();
                throw new HttpRequestException("connection closed");
            },
        };
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "中文");
        var outcome = await batch.RunAsync([item.Id], cancellation: stop.Token);
        Assert.Equal(0, outcome.Failed);
        Assert.Equal(0, outcome.Translated);
        Assert.Equal(1, bench.Store.Count());
    }

    [Fact]
    public async Task Cancelling_midway_keeps_what_was_already_filed()
    {
        using var bench = new Bench();
        for (var i = 0; i < 5; i++)
        {
            bench.Store.Append("line " + i, "ZCode", Noon.AddMinutes(i));
        }

        var model = new FakeModel
        {
            Reply = text =>
            {
                if (text.EndsWith("2"))
                {
                    throw new OperationCanceledException();
                }

                return "【译】" + text;
            },
        };

        var ids = bench.Store.Recent(limit: 5).Select(entry => entry.Id).ToList();
        var batch = new TranslationBatch(bench.Store, bench.Pipeline, new ExclusionPolicy(), model, "中文");

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => batch.RunAsync(ids));

        // "line 4", "line 3" landed before "line 2" cancelled the run.
        var translations = bench.Store.Recent(limit: 10).Where(entry => entry.TranslatedFrom is not null).ToList();
        Assert.Equal(2, translations.Count);
    }

    [Fact]
    public void Batch_results_carry_the_link_to_their_originals()
    {
        using var bench = new Bench();
        var original = bench.Store.Append("link me", "ZCode", Noon);
        bench.Pipeline.RecordTranslation("链接我", original.Id);

        var saved = bench.Store.Recent(limit: 5).Single(entry => entry.Text == "链接我");
        Assert.Equal(original.Id, saved.TranslatedFrom);
        Assert.Equal("Shiyu", saved.SourceApp);
    }
    // ── AI 动作的结果存为条目（评审 2026-10-16 F-17）──

    [Fact]
    public void A_saved_action_result_is_a_new_entry_whose_note_names_its_sources()
    {
        using var bench = new Bench();
        var first = bench.Store.Append("周一的会议纪要：预算还差两万", "ZCode", Noon);
        var second = bench.Store.Append("客户电话：下周三前给报价", "ZCode", Noon);

        var saved = bench.Pipeline.RecordActionResult("  合并后的笔记正文  ", AgentActionKind.MergeIntoNote, [first, second]);

        Assert.NotNull(saved);
        var stored = bench.Store.Get(saved!.Id)!;
        Assert.Equal("合并后的笔记正文", stored.Text);
        Assert.Equal("Shiyu", stored.SourceApp);
        Assert.Equal("由「合并成笔记」生成，来自 2 条：「周一的会议纪要：预算还差…」「客户电话：下周三前给报价」", stored.Note);
        Assert.Equal(3, bench.Store.Count());
    }

    [Fact]
    public void An_action_result_blocked_by_an_exclusion_rule_is_not_saved()
    {
        using var bench = new Bench(new ExclusionPolicy(
            [new ExclusionRule(ExclusionRuleKind.ContentPattern, "sekrit")]));
        var source = bench.Store.Append("safe text", "ZCode", Noon);

        var saved = bench.Pipeline.RecordActionResult("the sekrit summary", AgentActionKind.Summarise, [source]);

        Assert.Null(saved);
        Assert.Equal(1, bench.Store.Count());
    }

    [Fact]
    public void Saving_an_answer_cannot_restore_a_removed_or_newly_excluded_source_in_its_note()
    {
        using var bench = new Bench();
        var original = bench.Store.Append("original excerpt", "notes", Noon);
        bench.Pipeline.UseExclusions(new ExclusionPolicy([ExclusionRule.ForSourceApp("notes")]));
        Assert.Null(bench.Pipeline.RecordActionResult("summary", AgentActionKind.Summarise, [original]));
        Assert.Equal(1, bench.Store.Count());
        bench.Pipeline.UseExclusions(new ExclusionPolicy());
        bench.Store.Delete(original.Id);
        Assert.Null(bench.Pipeline.RecordActionResult("summary", AgentActionKind.Summarise, [original]));
        Assert.Equal(0, bench.Store.Count());
    }

    [Fact]
    public void An_empty_action_result_is_not_saved()
    {
        using var bench = new Bench();
        var source = bench.Store.Append("text", "ZCode", Noon);

        Assert.Null(bench.Pipeline.RecordActionResult("   ", AgentActionKind.Rewrite, [source]));
        Assert.Equal(1, bench.Store.Count());
    }
}
