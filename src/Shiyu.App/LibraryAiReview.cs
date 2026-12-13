using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class LibraryWindow
{
    private CancellationTokenSource? _checkingAi;
    private AppSettings? _reviewSettings;

    private void RunAgent(AgentActionKind kind) => ReviewHistory(kind);
    private void RunTranslateBatch() => ReviewHistory(null);

    private static bool SameAiSettings(AppSettings before, AppSettings after, bool batch)
        => before.Backend == after.Backend && before.BackendPresetId == after.BackendPresetId
           && before.ExclusionRules.SequenceEqual(after.ExclusionRules)
           && (!batch || (before.TargetLanguage == after.TargetLanguage && before.SourceLanguage == after.SourceLanguage));

    internal void RefreshAiTarget(AppSettings current)
    {
        SyncMoreMenuActions();
        if (EntryList.SelectedItems.Count > 1 && _agentRun is null) UpdateDetail();
        if (_reviewSettings is { } before && !SameAiSettings(before, current, batch: true))
        {
            ClearAiReview();
            ShowLightFeedback("发送设置已变化，请重新核对。");
        }
    }

    private bool ClearAiReview()
    {
        if (AiReviewHost.Child is null && _checkingAi is null) return false;
        var previous = _checkingAi;
        _checkingAi = null;
        _reviewSettings = null;
        AiReviewHost.Child = null;
        AiReviewHost.Visibility = Visibility.Collapsed;
        previous?.Cancel();
        return true;
    }

    private Entry[] OrderedAiSelection()
    {
        var selected = SelectedItems();
        var byId = selected.ToDictionary(item => item.Id);
        var order = _selectionOrder.Arrange([.. selected.Select(item => item.Id)]);
        return order.Select(id =>
        {
            var item = byId[id];
            return new Entry(id, item.Text, item.SourceApp, item.CreatedAt)
            {
                Kind = item.Kind,
                TranslatedFrom = item.TranslatedFrom,
                Expression = item.Expression,
            };
        }).ToArray();
    }

    // Nothing can reach a model on the first pass. The second pass recomputes
    // eligibility and checks the store, not just the visible selection count.
    private async void ReviewHistory(AgentActionKind? kind, HistoryAiPlan? confirmed = null)
    {
        if (_logPageActive || !IsVisible || _translateBatch is not null || _previewOpen) return;
        var prior = _reviewSettings;
        ClearAiReview();
        var settings = _settings();
        if (!settings.Backend.IsConfigured || !KeyOrigin.IsServiceAddress(settings.BackendBaseUrl))
        {
            ShowLightFeedback("请先在「设置 → 翻译」配置自备模型。");
            return;
        }
        if (confirmed is not null && (prior is null || !SameAiSettings(prior, settings, kind is null)))
        {
            ShowLightFeedback("发送设置已变化，未发送。请重新核对。");
            return;
        }
        var rows = OrderedAiSelection();
        if (rows.Length == 0 || (kind is null && _pipeline is null))
        {
            ShowLightFeedback("请先选中要处理的文本条目。");
            return;
        }

        _reviewSettings = settings;
        using var check = _checkingAi = new CancellationTokenSource();
        var token = check.Token;
        try
        {
            ShowAiNotice("正在核对选中条目…", "核对期间不会发送。", null, null);
            var plan = await Task.Run(() =>
            {
                var reviewed = HistoryAiPlan.Create(settings, kind, rows, token);
                return confirmed is null || (confirmed.Matches(reviewed) && _store.HasCurrentSources(reviewed.Sources, token))
                    ? reviewed : null;
            }, token);
            if (_checkingAi != check || token.IsCancellationRequested) return;
            _checkingAi = null;
            if (plan is null || _logPageActive || !IsVisible || _previewOpen || _translateBatch is not null
                || !SameAiSettings(settings, _settings(), kind is null)
                || !plan.SelectedIds.SequenceEqual(_selectionOrder.Arrange([.. SelectedItems().Select(row => row.Id)])))
            {
                ClearAiReview();
                ShowLightFeedback("条目或设置已变化，未发送。请重新核对。");
                return;
            }
            if (plan.Sources.Count == 0)
            {
                ClearAiReview();
                ShowLightFeedback($"已跳过全部 {plan.Skipped} 条，无可发送的文本。");
                return;
            }
            if (confirmed is null)
            {
                ShowSendReview(plan);
                return;
            }
            ClearAiReview();
            if (kind is { } action) SendAgent(action, plan, settings);
            else SendTranslationBatch(plan, settings);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // expected: another selection, page or action replaced this review.
        }
        catch (Exception failure)
        {
            if (token.IsCancellationRequested) return;
            Log.Event(LogEvent.AgentActionFailed, failure, ("review", 1));
            ClearAiReview();
            ShowError("未发送", "核对条目失败，请刷新列表后再试。");
        }
    }

    private void ShowSendReview(HistoryAiPlan plan)
    {
        var label = plan.Action is { } kind ? AgentActions.Label(kind)
            : $"批量翻译 · {LanguageOptions.ToDisplay(plan.SourceLanguage)} → {LanguageOptions.ToDisplay(plan.TargetLanguage)}";
        var scope = $"已选 {plan.SelectedIds.Count} 条 · 发送 {plan.Sources.Count} 条 · 跳过 {plan.Skipped} 条";
        if (plan.Skipped > 0)
        {
            var reasons = new List<string>();
            if (plan.Excluded > 0) reasons.Add($"排除规则 {plan.Excluded}");
            if (plan.Skipped > plan.Excluded)
            {
                var other = plan.Action is null ? "非文本、空白或译文" : "非文本或空白";
                reasons.Add($"{other} {plan.Skipped - plan.Excluded}");
            }
            scope += $"（{string.Join("，", reasons)}）";
        }
        var method = plan.Action is null ? "按选中顺序逐条发送正文，译文自动存入历史。" : "按选中顺序合并发送正文，不附带备注或其他记录。";
        ShowAiNotice($"{label} · {plan.Origin} · {plan.Model}", $"{scope}\n{method}",
            $"确认发送 {plan.Sources.Count} 条", () => ReviewHistory(plan.Action, plan));
    }

    // Each notice owns its own buttons. A queued click from a previous
    // confirmation cannot approve the new target, even at the same count.
    private void ShowAiNotice(string title, string body, string? primary, Action? submit, string dismiss = "取消")
    {
        DetailNotice.IsOpen = false;
        var panel = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        panel.Children.Add(actions);
        var words = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        var head = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        head.SetResourceReference(TextBlock.FontWeightProperty, "Weight.Emphasis");
        words.Children.Add(head);
        var detail = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        words.Children.Add(detail);
        panel.Children.Add(words);
        bool Current() => AiReviewHost.Child == panel && AiReviewHost.IsVisible && !_logPageActive && !_previewOpen;
        var cancel = BuildBatchButton(dismiss, () =>
        {
            if (Current() && ClearAiReview()) EntryList.Focus();
        });
        actions.Children.Add(cancel);
        if (submit is not null && primary is not null)
        {
            var send = BuildBatchButton(primary, () =>
            {
                if (Current()) submit();
            });
            send.SetResourceReference(StyleProperty, "AccentButton");
            AutomationProperties.SetHelpText(send, $"{title}。{body}");
            actions.Children.Add(send);
        }
        AiReviewHost.Child = panel;
        AiReviewHost.Visibility = Visibility.Visible;
        if (IsActive && dismiss == "取消") cancel.Focus();
    }

    private void OfferBatchRetry(HistoryAiPlan plan, TranslationBatch batch, string report, HistoryFilter filter, int depth)
    {
        var failed = batch.FailedIds.ToHashSet();
        if (failed.Count == 0) return;
        var originals = plan.Sources.Where(row => failed.Contains(row.Id)).ToArray();
        ShowAiNotice("批量翻译 · 有未完成的条目", report, $"重试失败的 {failed.Count} 条…",
            () => SelectFailedRows(originals, filter, depth), "关闭");
    }

    // Successful writes reload the first page. Reopen only the pages this
    // batch came from (plus the new rows), never scan the entire history.
    private async void SelectFailedRows(Entry[] originals, HistoryFilter filter, int depth)
    {
        ClearAiReview();
        using var check = _checkingAi = new CancellationTokenSource();
        try
        {
            ShowAiNotice("正在找回失败的原条目…", "只恢复选择，确认前不会发送。", null, null);
            var remaining = originals.Select(row => row.Id).ToHashSet();
            remaining.ExceptWith(_items.Select(row => row.Id));
            var initialPage = _browser.Loaded.FirstOrDefault();
            while (remaining.Count != 0 && _browser.Filter == filter && _browser.HasMore && _browser.Loaded.Count < depth)
            {
                var before = _browser.Loaded.Count;
                if (_browser.LoadMore() == 0) break;
                var more = _browser.Loaded.Skip(before).ToList();
                Append(more);
                remaining.ExceptWith(more.Select(row => row.Id));
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (_checkingAi != check) return;
                if (!ReferenceEquals(initialPage, _browser.Loaded.FirstOrDefault())) break;
            }
            _checkingAi = null;
            ClearAiReview();
            var rows = _items.ToDictionary(row => row.Id);
            if (_browser.Filter != filter || originals.Any(entry => !rows.TryGetValue(entry.Id, out var row)
                || row.Text != entry.Text || row.SourceApp != entry.SourceApp || row.CreatedAt != entry.CreatedAt
                || row.Kind != EntryKind.Text || row.TranslatedFrom is not null || row.Expression is not null))
            {
                ShowLightFeedback("失败的原条目已变化或不在列表中，请重新选择。");
                return;
            }
            if (!EntryList.SelectRows(originals.Select(entry => rows[entry.Id])))
            {
                ShowLightFeedback("无法恢复完整选择，未发送。");
                return;
            }
            _selectionOrder.Replace(originals.Select(entry => entry.Id));
            EntryList.ScrollIntoView(rows[originals[0].Id]);
            ReviewHistory(null);
        }
        catch (Exception failure)
        {
            if (check.IsCancellationRequested) return;
            Log.Event(LogEvent.BatchTranslationFailed, failure, ("retry", 1));
            ClearAiReview();
            ShowError("未重试", "无法找回原条目，请刷新后重新选择。");
        }
    }
}
