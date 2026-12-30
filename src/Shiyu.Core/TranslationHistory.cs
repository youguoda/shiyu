namespace Shiyu.Core;

public enum TranslationSave { Unavailable, Saved, AlreadyPresent, Excluded }

public sealed partial class EntryStore
{
    /// <summary>
    /// Panel and reverse input have an original string, not a selected id.
    /// Use the newest matching text, never a pinned image label or another
    /// translation. The link decision and insert share the store's write lock.
    /// </summary>
    internal TranslationSave KeepTranslation(string original, string translated, ExclusionPolicy policy, DateTimeOffset at)
        => Write(() =>
        {
            long? sourceId = null;
            string? sourceApp = null;
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT id, source_app FROM entries
                    WHERE +kind = 0 AND translated_from IS NULL AND expression_original IS NULL AND text = $original
                    ORDER BY created_at DESC, id DESC LIMIT 1;
                    """;
                command.Parameters.AddWithValue("$original", original);
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    sourceId = reader.GetInt64(0);
                    sourceApp = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }

            if (policy.Excludes(new ClipboardSnapshot(original, sourceApp, false))) return TranslationSave.Excluded;
            if (MostRecent() is { Kind: EntryKind.Text } newest && newest.Text == translated
                && newest.TranslatedFrom == sourceId) return TranslationSave.AlreadyPresent;
            AppendTranslation(translated, "Shiyu", at, sourceId);
            return TranslationSave.Saved;
        });

    /// <summary>
    /// One entry by id, or null — the batch translator's lookup. The one read
    /// that joins the payload table: the caller asked for a single entry, so
    /// the thumbnails and formatted forms ride along.
    /// </summary>
    public Entry? Get(long id)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       b.thumbnail, b.html, b.rtf,
                       {TagsColumn}
                FROM entries
                LEFT JOIN entry_blobs b ON b.entry_id = entries.id
                WHERE entries.id = $id;
                """;
            command.Parameters.AddWithValue("$id", id);

            return ReadEntriesWithBlobs(command).FirstOrDefault();
        }
    }

    /// <summary>
    /// Files a translation as a first-class entry, linked to what it came
    /// from. It is the user's kept work, not a copy they made — the list says
    /// so through the link, and it deletes like anything else.
    /// </summary>
    public Entry AppendTranslation(string text, string? sourceApp, DateTimeOffset createdAt, long? translatedFrom)
        => AppendModelResult(text, sourceApp, createdAt, translatedFrom, null, [])!;

    // The source check, result and source note must land together. A delayed
    // answer must not resurrect an excerpt from a deleted or replaced source.
    internal Entry? AppendModelResult(string text, string? sourceApp, DateTimeOffset createdAt, long? translatedFrom,
        string? note, IReadOnlyList<Entry> sources)
        => Write<Entry?>(() =>
        {
            using var write = BeginWrite();
            if (sources.Count != 0 && !MatchSources(sources, write.Transaction, default)) return null;

            // Classified here rather than left NULL for a backfill: the
            // startup backfill is gone (O-22), so every text row arrives with
            // its subtype, 'None' included.
            var subtype = SubtypeClassifier.Detect(text);

            using var command = _connection.CreateCommand();
            command.Transaction = write.Transaction;
            command.CommandText = """
                INSERT INTO entries (text, source_app, created_at, kind, sub_type, translated_from, note)
                VALUES ($text, $sourceApp, $createdAt, 0, $subtype, $from, $note)
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$text", text);
            command.Parameters.AddWithValue("$sourceApp", (object?)sourceApp ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", createdAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$subtype", subtype.ToString());
            command.Parameters.AddWithValue("$from", (object?)translatedFrom ?? DBNull.Value);
            command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);

            var id = (long)command.ExecuteScalar()!;
            write.Commit();
            CountChanged();
            return new Entry(id, text, sourceApp, createdAt) { Subtype = subtype, TranslatedFrom = translatedFrom, Note = note };
        });
}

public sealed partial class ClipboardPipeline
{
    public TranslationSave KeepTranslation(string original, string translated)
    {
        if (string.IsNullOrWhiteSpace(translated)) return TranslationSave.Unavailable;
        var policy = _exclusions;
        if (policy.Excludes(new ClipboardSnapshot(translated, "Shiyu", false))) return TranslationSave.Excluded;
        return _store.KeepTranslation(original, translated, policy, _clock.GetUtcNow());
    }

    /// <summary>
    /// Keeps a translation the user asked to keep. It passes the same
    /// exclusion gate as any copy — being our own output earns no pass: a
    /// translation of something excluded by content rule stays out too.
    /// </summary>
    public bool RecordTranslation(string translated, long? translatedFrom, string? sourceApp = "Shiyu")
    {
        if (_exclusions.Excludes(new ClipboardSnapshot(translated, sourceApp, false)))
        {
            return false;
        }

        _store.AppendTranslation(translated, sourceApp, _clock.GetUtcNow(), translatedFrom);
        return true;
    }

    internal bool RecordBatchTranslation(string translated, Entry original)
    {
        var policy = _exclusions;
        return !policy.Excludes(new ClipboardSnapshot(original.Text, original.SourceApp, false))
            && !policy.Excludes(new ClipboardSnapshot(translated, "Shiyu", false))
            && _store.AppendModelResult(translated, "Shiyu", _clock.GetUtcNow(), original.Id, null, [original]) is not null;
    }

    /// <summary>
    /// 把 AI 动作的结果存成一条新记录（评审 2026-10-16 F-17：合并成笔记的结果天然是一条新记录），备注写明
    /// 由哪个动作、从哪几条来。与收下译文同一道排除闸口；空结果或被排除时什么都不存，返回 null。
    /// </summary>
    public Entry? RecordActionResult(
        string result, AgentActionKind kind, IReadOnlyList<Entry> sources, string? sourceApp = "Shiyu")
    {
        var text = result.Trim();
        var policy = _exclusions;
        if (text.Length == 0 || policy.Excludes(new ClipboardSnapshot(text, sourceApp, false))
            || CaptureGate.SplitSendable(sources, policy).Skipped > 0)
        {
            return null;
        }

        var note = AgentActions.ResultNote(kind, sources);
        if (policy.Excludes(new ClipboardSnapshot(note, sourceApp, false))) return null;
        return _store.AppendModelResult(text, sourceApp, _clock.GetUtcNow(), null, note, sources);
    }
}

/// <param name="FailureReason">第一条失败的人话原因（若有过失败）；全部成功或只是跳过时为 null。批量结束的报告带着它，用户才知道"失败"该去修什么。</param>
public sealed record TranslationBatchResult(int Translated, int Skipped, int Failed, string? FailureReason = null);

/// <summary>
/// Translates a chosen set of entries and files each result as a linked
/// translation entry.
///
/// The standing rule of the model features holds here too: only what the user
/// selected is sent, one entry per request, nothing neighbouring — and every
/// request is kept in <see cref="SentRequests"/> precisely so a test can
/// prove it.
/// </summary>
public sealed class TranslationBatch(
    EntryStore store,
    ClipboardPipeline pipeline,
    ExclusionPolicy exclusions,
    IStreamingModel model,
    string targetLanguage,
    string? sourceLanguage = null)
{
    private readonly List<ModelRequest> _sent = [];
    private readonly List<long> _failedIds = [];

    public IReadOnlyList<ModelRequest> SentRequests => _sent;
    public IReadOnlyList<long> FailedIds => _failedIds;

    public static string PromptFor(string target, string? source) => $"""
        Translate the user's text into {target}{(source is { Length: > 0 } ? $" from {source}" : "")}.
        Output only the translation — no preamble, no notes, no quoting the original.
        """;

    public Task<TranslationBatchResult> RunAsync(
        IReadOnlyList<long> entryIds,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken cancellation = default)
        => RunCoreAsync(entryIds, null, progress, cancellation);

    /// <summary>
    /// Only the confirmed subset may be sent. A newer policy can shrink it,
    /// never enlarge it. Recheck before each request and before filing its result.
    /// </summary>
    public Task<TranslationBatchResult> RunReviewedAsync(HistoryAiPlan approved, Func<AppSettings> currentSettings,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellation = default)
    {
        if (approved.Action is not null || targetLanguage != approved.TargetLanguage || sourceLanguage != approved.SourceLanguage)
            throw new ArgumentException("批量翻译与确认的语向不一致。", nameof(approved));
        var expected = approved.Sources.ToDictionary(row => row.Id);
        var target = currentSettings().Backend;
        bool StillAllowed(Entry entry)
        {
            var current = currentSettings();
            return target == current.Backend && approved.MatchesTarget(current) && HistoryAiPlan.SameSource(expected[entry.Id], entry)
                && !current.BuildExclusionPolicy().Excludes(new ClipboardSnapshot(entry.Text, entry.SourceApp, false));
        }
        return RunCoreAsync([.. approved.Sources.Select(entry => entry.Id)], StillAllowed, progress, cancellation);
    }

    private async Task<TranslationBatchResult> RunCoreAsync(IReadOnlyList<long> entryIds, Func<Entry, bool>? allowed,
        IProgress<(int Done, int Total)>? progress, CancellationToken cancellation)
    {
        _sent.Clear();
        _failedIds.Clear();
        var translated = 0;
        var skipped = 0;
        var done = 0;
        string? failureReason = null;

        foreach (var id in entryIds)
        {
            if (cancellation.IsCancellationRequested)
            {
                break;
            }

            var entry = store.Get(id);
            done++;

            // Null (deleted mid-run), already a translation (translating a
            // translation chains noise), or excluded: none of these are sent.
            if (entry is null
                || entry.TranslatedFrom is not null
                || entry.Expression is not null
                || entry.Kind != EntryKind.Text
                || allowed?.Invoke(entry) == false
                || exclusions.Excludes(new ClipboardSnapshot(entry.Text, entry.SourceApp, false)))
            {
                skipped++;
                progress?.Report((done, entryIds.Count));
                continue;
            }

            var request = new ModelRequest(PromptFor(targetLanguage, sourceLanguage), entry.Text);
            _sent.Add(request);

            var builder = new System.Text.StringBuilder();
            var reading = true;
            try
            {
                await foreach (var piece in model.StreamAsync(request, cancellation))
                {
                    cancellation.ThrowIfCancellationRequested();
                    builder.Append(piece);
                }

                cancellation.ThrowIfCancellationRequested();
                reading = false;
                var result = builder.ToString().Trim();
                if (result.Length == 0)
                {
                    _failedIds.Add(entry.Id);
                    failureReason ??= "模型没有返回正文";
                }
                else if (allowed?.Invoke(entry) != false && pipeline.RecordBatchTranslation(result, entry))
                {
                    translated++;
                }
                else
                {
                    // The exclusion gate refused the translation itself.
                    skipped++;
                }
            }
            catch (Exception failure) when (reading && TranslationCancellation.IsCallerStop(cancellation, failure))
            {
                // expected: 只处理请求被中断的异常，不能掩盖存储失败。保留之前已完成的条目。
                break;
            }
            catch (OperationCanceledException)
            {
                if (reading) _failedIds.Add(entry.Id);
                progress?.Report((done, entryIds.Count));
                throw;
            }
            catch (Exception failure)
            {
                // One unreachable entry does not take the batch down; the
                // rest keep going and the summary says how many fell —
                // with the first reason in plain words, because "失败 3 条"
                // without a why is a dead end. 只记人话：意外的英文异常
                // 原文对用户不是信息；哪一条、为什么，日志里补齐（O-24）。
                Log.Event(LogEvent.TranslationFailed, failure, ("batch", 1), ("done", done));
                _failedIds.Add(entry.Id);
                failureReason ??= failure is TranslationFailedException plain
                    ? plain.Message
                    : "翻译服务不可用";
            }

            progress?.Report((done, entryIds.Count));
        }

        return new TranslationBatchResult(translated, skipped, _failedIds.Count, failureReason);
    }
}
