using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 管理窗的「翻译记录」页（用户需求 2026-10-09）：翻译框与反向输入框的每一次翻译，新的在前；
/// 搜原文或译文、复制译文或原文、删除（可撤销）、清空全部（不可撤销，走确认）。与剪贴板历史
/// 是两本账——只有明确「收藏这对表达」会向历史保存；历史页的键与命令也不越界到这里。
/// </summary>
public partial class LibraryWindow
{
    private bool _logPageActive;
    private bool _logHooked;
    private int _logSelfWrites;
    private DispatcherTimer? _logSearchDebounce;

    /// <summary>刚删掉、5 秒内还能撤销的翻译记录（与历史页的撤销共用一条撤销条）。</summary>
    private List<TranslationRecord>? _undoLog;

    /// <summary>此刻展开着显示全文的那一行（只有单选时才有）。</summary>
    private TranslationLogItem? _expandedLog;

    /// <summary>空态里「去设置」用：打开设置窗并定位到某一项。</summary>
    internal Action<string>? OpenSettingsAt { get; init; }

    /// <summary>切到翻译记录页（设置里的「查看翻译记录」、探针）。</summary>
    public void ShowTranslationLogPage() => SwitchPage(log: true);

    private void OnHistoryTabClick(object sender, RoutedEventArgs e) => SwitchPage(log: false);

    private void OnLogTabClick(object sender, RoutedEventArgs e) => SwitchPage(log: true);

    private void SwitchPage(bool log)
    {
        // 页签是 ToggleButton：点已选中的那个会把它点掉，这里总是摆回"只有当前页亮着"。
        HistoryTab.IsChecked = !log;
        LogTab.IsChecked = log;

        if (_logPageActive != log)
        {
            if (log)
            {
                ClearAiReview();
                if (_agentRun is { State: TranslationState.Streaming }) CloseAgentView();
                _translateBatch?.Cancel();
            }

            // 撤销跟着它的页走：切页即结清——Z 不该在另一页撤销这一页的删除。
            CommitUndoExpiry();
            HideToast();
            _logPageActive = log;

            var history = log ? Visibility.Collapsed : Visibility.Visible;
            var logPage = log ? Visibility.Visible : Visibility.Collapsed;
            SearchPill.Visibility = history;
            FilterButton.Visibility = history;
            CountLabel.Visibility = history;
            HistoryCommands.Visibility = history;
            HistoryContent.Visibility = history;
            LogSearchPill.Visibility = logPage;
            LogCountLabel.Visibility = logPage;
            LogCommands.Visibility = logPage;
            LogContent.Visibility = logPage;

            MoveToast(log ? LogContent : ListSide);
            Title = log ? "拾语 · 翻译记录" : "拾语 · 历史";
        }

        if (log)
        {
            HookLog();
            ReloadLog();
            LogList.Focus();
        }
        else
        {
            EntryList.Focus();
        }
    }

    /// <summary>撤销条只有一个：切页时把它搬到当前页的列表上（位置与边距不变）。</summary>
    private void MoveToast(Panel host)
    {
        if (ToastHost.Parent is Panel current && !ReferenceEquals(current, host))
        {
            current.Children.Remove(ToastHost);
            host.Children.Add(ToastHost);
        }
    }

    /// <summary>头一次进这一页才订阅：大多数时候用户只看历史，翻译记录的变动不必叫醒这扇窗。</summary>
    private void HookLog()
    {
        if (_logHooked)
        {
            return;
        }

        _logHooked = true;
        _store.TranslationLogChanged += OnLogChanged;
        Closed += (_, _) => _store.TranslationLogChanged -= OnLogChanged;
    }

    /// <summary>别处的变动（两个框新记了一条、设置里清空、到期清理在后台跑完）：在场就重读。</summary>
    private void OnLogChanged()
    {
        if (_logSelfWrites > 0)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            RefreshLogIfShown();
        }
        else
        {
            Dispatcher.BeginInvoke(RefreshLogIfShown);
        }
    }

    private void RefreshLogIfShown()
    {
        if (_logPageActive)
        {
            ReloadLog();
        }
    }

    private void OnLogSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (LogClearButton is not null) LogClearButton.IsEnabled = false;
        if (_logSearchDebounce is null)
        {
            _logSearchDebounce = new DispatcherTimer { Interval = SearchDelay };
            _logSearchDebounce.Tick += (_, _) =>
            {
                _logSearchDebounce.Stop();
                ReloadLog();
            };
        }

        _logSearchDebounce.Stop();
        _logSearchDebounce.Start();
    }

    /// <summary>
    /// 重读一遍：尽量按 id 保住选中（用户正看着的那条不该跳走）；被删掉了就停在原来的位置。
    /// 计数与历史页同口径——"显示数 / 总数"。
    /// </summary>
    private void ReloadLog(int? keepIndex = null)
    {
        _logSearchDebounce?.Stop();
        _logDrag = null;
        var query = LogSearchBox.Text.Trim();
        var searching = query.Length > 0;
        var previous = (LogList.SelectedItem as TranslationLogItem)?.Id;
        var now = DateTimeOffset.UtcNow;
        var clamp = 3 * ThemeManager.Content.ContentLine;

        var items = _store.TranslationLog(searching ? query : null, vocabularyOnly: _vocabularyOnly)
            .Select(record => new TranslationLogItem(
                record,
                (record.Word is not null ? "★ 生词  ·  " : string.Empty) + TranslationLogText.Meta(record, now),
                TranslationLogText.OneLine(record.Original),
                clamp))
            .ToList();
        LogList.ItemsSource = items;

        _logAnchor = _logLead = -1;
        var index = previous is { } id ? items.FindIndex(item => item.Id == id) : -1;
        if (index < 0 && keepIndex is { } at)
        {
            index = Math.Min(at, items.Count - 1);
        }

        if (index < 0 && items.Count > 0)
        {
            index = 0;
        }

        LogList.SelectedIndex = index;
        if (index >= 0)
        {
            LogList.ScrollIntoView(items[index]);
        }

        var total = _store.CountTranslationLog(vocabularyOnly: _vocabularyOnly);
        LogCountLabel.Text = $"{items.Count} / {total}";
        var fullLog = !_vocabularyOnly && !searching;
        LogClearButton.IsEnabled = fullLog && total > _store.CountTranslationLog(vocabularyOnly: true);
        LogClearButton.ToolTip = fullLog ? "清空普通翻译记录，保留生词和剪贴板历史" : "退出生词筛选并清除搜索后才可清空普通记录";
        LogExportButton.IsEnabled = !_exportingLog && items.Count > 0;
        LogExportButton.ToolTip = _vocabularyOnly ? "导出生词本（Anki CSV 或 Markdown）" : "导出翻译记录（CSV 或 Markdown）";
        System.Windows.Automation.AutomationProperties.SetName(LogExportButton, _vocabularyOnly ? "导出生词本" : "导出翻译记录");
        System.Windows.Automation.AutomationProperties.SetName(LogVocabularyButton,
            _vocabularyOnly ? "已筛选生词，显示全部翻译记录" : "只看生词");
        ShowLogEmpty(_vocabularyOnly && items.Count == 0 && !searching
            ? new EmptyStateCopy("生词本还是空的", "查一个英文单词时，点词典卡上的 ☆ 就收进来了。", false)
            : TranslationLogText.Empty(items.Count, searching, _settings().TranslationLogEnabled));
        UpdateLogCommands();
    }

    /// <summary>「生词」筛选开着（评审 2026-10-16 F-09）：列表只放收进生词本的，导出走 Anki 的格式。</summary>
    private bool _vocabularyOnly;

    private void OnLogVocabularyToggle(object sender, RoutedEventArgs e)
    {
        _vocabularyOnly = !_vocabularyOnly;
        LogVocabularyGlyph.Text = _vocabularyOnly ? "\uE735" : "\uE734";
        LogVocabularyButton.ToolTip = _vocabularyOnly ? "正在只看生词 · 再点看全部" : "只看收进生词本的词";
        ReloadLog();
    }

    private void ShowLogEmpty(EmptyStateCopy? copy)
    {
        if (copy is null)
        {
            LogEmpty.Visibility = Visibility.Collapsed;
            return;
        }

        LogEmpty.Title = copy.Headline;
        LogEmpty.Description = copy.Hint;
        LogEmpty.Content = copy.OfferClear
            ? EmptyAction("清除搜索", () => LogSearchBox.Clear())
            : !_settings().TranslationLogEnabled && OpenSettingsAt is { } open
                ? EmptyAction("去设置", () => open("translate.log"))
                : null;
        LogEmpty.Visibility = Visibility.Visible;
    }

    private static Button EmptyAction(string text, Action act)
    {
        var button = new Button { Content = text, Padding = new Thickness(16, 5, 16, 5), Cursor = Cursors.Hand };
        button.Click += (_, _) => act();
        return button;
    }

    private void OnLogSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_movingLogSelection)
        {
            _logAnchor = _logLead = LogList.SelectedIndex;
        }

        UpdateLogExpansion();
        UpdateLogCommands();
    }

    /// <summary>
    /// 单独选中的那一行展开、显示全部（用户需求 2026-10-10：翻译记录里点一下就能看全文）：
    /// 原文整段、结果按 Markdown 排。多选时都收起——全选了要删，不该把整页撑开。键盘
    /// ↑↓ 走的也是选择，展开跟着走。
    /// </summary>
    private void UpdateLogExpansion()
    {
        var only = LogList.SelectedItems.Count == 1 ? LogList.SelectedItem as TranslationLogItem : null;
        if (ReferenceEquals(only, _expandedLog))
        {
            return;
        }

        if (_expandedLog is { } previous)
        {
            previous.SelectedText = null;
            previous.Expanded = false;
        }

        _expandedLog = only;
        if (only is not null)
        {
            only.Expanded = true;
        }
    }

    private void UpdateLogCommands()
    {
        var any = LogList.SelectedItems.Count > 0;
        LogCopyButton.IsEnabled = any;
        LogCopyOriginalButton.IsEnabled = any;
        LogEditButton.IsEnabled = any;
        LogDeleteButton.IsEnabled = any;
    }

    /// <summary>选中的行，按列表里的先后（多选时 SelectedItems 是点选的先后）。</summary>
    private List<TranslationLogItem> SelectedLogItems()
    {
        var selection = LogList.SelectedItems.Cast<TranslationLogItem>().ToHashSet();
        return selection.Count < 2 ? [.. selection] : LogList.Items.Cast<TranslationLogItem>().Where(selection.Contains).ToList();
    }

    private static string LogText(IEnumerable<TranslationLogItem> items, bool translated)
        => string.Join(Environment.NewLine + Environment.NewLine,
            items.Select(item => translated ? item.Record.Translated : item.Record.Original));

    private void OnLogTextSelection(object sender, RoutedEventArgs e)
    {
        if (sender is not MarkdownBox { IsVisible: true, DataContext: TranslationLogItem item } box
            || !ReferenceEquals(item, _expandedLog) || box.Shown != item.Translated) return;
        // Keep the explicit range on the expanded row, even when WPF recycles
        // the visual while the user moves to the toolbar. Empty is not null.
        item.SelectedText = box.Selection.IsEmpty ? null : box.Selection.Text;
    }

    private static string LogCopyTarget(IReadOnlyList<TranslationLogItem> items, bool translated)
        => translated && items is [{ SelectedText: { } text }] ? text : LogText(items, translated);

    private void OnLogCopyTranslation(object sender, RoutedEventArgs e) => CopyLog(translated: true);

    private void OnEditTranslation(object sender, RoutedEventArgs e)
    {
        if (!_logPageActive || !IsVisible || SelectedLogItems() is not { Count: > 0 } selected) return;
        App.EditResult(LogCopyTarget(selected, translated: true));
    }

    private void OnLogCopyOriginal(object sender, RoutedEventArgs e) => CopyLog(translated: false);

    private void OnKeepLogExpression(object sender, RoutedEventArgs e)
    {
        if (!_logPageActive || sender is not Button { IsVisible: true, DataContext: TranslationLogItem item }
            || !ReferenceEquals(item, _expandedLog) || LogList.SelectedItems.Count != 1) return;
        try
        {
            var book = new ExpressionBook(_store, () => _settings().BuildExclusionPolicy(), TimeProvider.System);
            ShowLightFeedback(ExpressionUi.Feedback(book.SaveRecord(item.Record)));
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("expression", 1));
            ShowLightFeedback("收藏失败，请重试。");
        }
    }

    private void OnLogDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DragGrip.IsGrip(e.OriginalSource, LogList)
            && ItemsControl.ContainerFromElement(LogList, (DependencyObject)e.OriginalSource) is ListBoxItem)
        {
            CopyLog(translated: true, wholeRows: true);
        }
    }

    /// <summary>
    /// 复制：管理窗没有粘贴目标，复制就是这一页的"用"。多条之间空一行。经拾语自己的写入口，
    /// 不在剪贴板历史里再记一条（同历史页的复制）。
    /// </summary>
    private void CopyLog(bool translated, bool wholeRows = false)
    {
        var selected = SelectedLogItems();
        if (selected.Count == 0)
        {
            ShowLightFeedback("先选中一条记录");
            return;
        }

        var text = wholeRows ? LogText(selected, translated) : LogCopyTarget(selected, translated);
        if (text.Length == 0) return;
        if (_clipboard?.SetText(text) != true)
        {
            ShowLightFeedback("复制失败：剪贴板被其他程序占用，稍后再试");
            return;
        }

        var what = !translated ? "原文" : !wholeRows && selected is [{ SelectedText: not null }] ? "选中文字" : "译文";
        ShowLightFeedback(selected.Count == 1 ? $"已复制{what}" : $"已复制 {selected.Count} 条{what}");
    }

    /// <summary>按下的地方：只有按在一行上、挪过系统的拖动距离，才算拖出（用户需求 2026-10-28）。</summary>
    private (Point Origin, List<TranslationLogItem> Items)? _logDrag;

    /// <summary>方向键连选的锚点与游标（appa03-F001）：SelectedItems.Add 不推进 SelectedIndex。</summary>
    private int _logAnchor = -1;
    private int _logLead = -1;
    private bool _movingLogSelection;

    private void OnLogPressed(object sender, MouseButtonEventArgs e)
    {
        _logDrag = null;
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None || !DragGrip.IsGrip(e.OriginalSource, LogList)
            || ItemsControl.ContainerFromElement(LogList, (DependencyObject)e.OriginalSource)
                is not ListBoxItem { DataContext: TranslationLogItem pressed })
        {
            return;
        }

        // 单击会改变选择、展开正文，越过拖动阈值时鼠标下的行可能已经换了。
        _logDrag = (e.GetPosition(LogList), LogDragItems(pressed));
    }

    private List<TranslationLogItem> LogDragItems(TranslationLogItem pressed)
        => LogList.SelectedItems.Contains(pressed) ? SelectedLogItems() : [pressed];

    private void OnLogReleased(object sender, MouseButtonEventArgs e) => _logDrag = null;

    /// <summary>
    /// 把词条拖到别的窗口（用户需求 2026-10-28）：带的是译文，和双击 / Enter / C 复制的同一份；
    /// 拖的那一行在多选里就带上全部选中的，多条之间空一行。
    /// </summary>
    private void OnLogMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _logDrag = null;
            return;
        }

        if (_logDrag is not { } drag)
        {
            return;
        }

        var here = e.GetPosition(LogList);
        if (Math.Abs(here.X - drag.Origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(here.Y - drag.Origin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        // 一次按下只拖一次：模态的拖放循环一结束，后面的移动不许再进去。
        _logDrag = null;
        var data = new DataObject();
        data.SetText(LogText(drag.Items, translated: true), TextDataFormat.UnicodeText);
        e.Handled = true;
        DragDrop.DoDragDrop(LogList, data, DragDropEffects.Copy);
    }

    private void OnLogDelete(object sender, RoutedEventArgs e) => DeleteLogSelection();

    private bool _exportingLog;

    private async Task<LogExportPlan?> PrepareLogExportAsync()
    {
        if (_logSearchDebounce is { IsEnabled: true }) ReloadLog();
        var query = LogSearchBox.Text.Trim();
        var words = _vocabularyOnly;
        var selected = SelectedLogItems().Select(item => item.Id).ToArray();
        var plan = await Task.Run(() => _store.PlanLogExport(query, words, selected));
        if (!IsVisible || !_logPageActive || words != _vocabularyOnly || query != LogSearchBox.Text.Trim()
            || !selected.SequenceEqual(SelectedLogItems().Select(item => item.Id))) return null;
        if (plan.SelectedCount != selected.Length || plan.AllCount == 0 || plan.FilteredCount == 0)
            throw new LogExportChangedException();
        return plan;
    }

    private async void OnLogExport(object sender, RoutedEventArgs e)
    {
        if (!_logPageActive || _exportingLog || !LogExportButton.IsEnabled) return;
        _exportingLog = true;
        LogExportButton.IsEnabled = false;
        try
        {
            if (await PrepareLogExportAsync() is not { } plan
                || ExportUi.ChooseLogScope(this, plan) is not { } scope) return;
            await ExportUi.SaveAsync(this, plan.VocabularyOnly ? "生词本" : "翻译记录",
                (writer, format) => plan.Write(scope, writer, format), ShowLightFeedback,
                plan.VocabularyOnly ? "个词" : "条");
        }
        catch (LogExportChangedException changed)
        {
            ShowLightFeedback(changed.Message);
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.BackupOperationFailed, failure, ("export", 1));
            ShowLightFeedback(ExportUi.FailureMessage(failure));
        }
        finally
        {
            _exportingLog = false;
            LogExportButton.IsEnabled = LogList.Items.Count > 0;
        }
    }

    /// <summary>删除所选：可撤销级（§6.5）不弹框，直接删 + 撤销条，与历史页同一个手感。</summary>
    private void DeleteLogSelection()
    {
        var selected = SelectedLogItems();
        if (selected.Count == 0)
        {
            return;
        }

        var index = LogList.SelectedIndex;
        var removed = new List<TranslationRecord>();
        _logSelfWrites++;
        try
        {
            foreach (var item in selected)
            {
                if (_store.DeleteTranslationRecord(item.Id))
                {
                    removed.Add(item.Record);
                }
            }
        }
        finally
        {
            _logSelfWrites--;
        }

        ReloadLog(keepIndex: index);
        if (removed.Count == 0)
        {
            return;
        }

        CommitUndoExpiry();
        _undoLog = removed;
        ShowUndoFeedback($"已删除 {removed.Count} 条");
    }

    /// <summary>撤销条与 Z 在翻译记录页落到这里：原样放回（同 id、同时间、同位置）。</summary>
    private void UndoLogDelete(List<TranslationRecord> records)
    {
        _undoLog = null;
        _logSelfWrites++;
        try
        {
            _store.RestoreTranslationRecords(records);
        }
        finally
        {
            _logSelfWrites--;
        }

        ReloadLog();
        HideToast();
        ShowLightFeedback($"已恢复 {records.Count} 条");
    }

    private void OnLogClearAll(object sender, RoutedEventArgs e)
    {
        if (!_logPageActive || !LogClearButton.IsEnabled || _vocabularyOnly || !string.IsNullOrWhiteSpace(LogSearchBox.Text))
            return;
        CommitUndoExpiry();
        HideToast();

        // Keep the live subscription during the modal dialog: new records still
        // need to appear if the user cancels, and a confirmed delete notifies too.
        try
        {
            var cleared = TranslationLogDialogs.AskClear(this, _store);
            if (cleared > 0) ShowLightFeedback($"已清空 {cleared} 条");
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("clear", 1));
            ShowLightFeedback("没能清空翻译记录，请重试。");
        }
    }

    /// <summary>
    /// 翻译记录页自己的一小套键：Enter / C 复制译文、O 复制原文、D / Delete 删除、Z 撤销、
    /// ↑↓ 走列表（焦点在搜索框里也走）、Ctrl+F 搜索、Esc 先清搜索词、Ctrl+W 关窗。
    /// 历史页的键（置顶、收藏、标签、预览……）在这里没有对象，一概不接。
    /// </summary>
    private void OnLogPageKeyDown(KeyEventArgs e, Key key, ModifierKeys modifiers)
    {
        var none = modifiers == ModifierKeys.None;
        var reading = Keyboard.FocusedElement is MarkdownBox || e.OriginalSource is MarkdownBox;
        var typing = Keyboard.FocusedElement == LogSearchBox || reading;
        if (reading && key is Key.Up or Key.Down or Key.Enter or Key.A or Key.Delete or Key.D or Key.Z) return;
        if (reading && key == Key.Escape)
        {
            e.Handled = true;
            if ((e.OriginalSource as MarkdownBox ?? Keyboard.FocusedElement as MarkdownBox) is { } box)
                box.Selection.Select(box.Selection.Start, box.Selection.Start);
            LogList.Focus();
            return;
        }

        if (_logSearchDebounce is { IsEnabled: true } && key is Key.Up or Key.Down or Key.Enter)
        {
            ReloadLog();
        }

        switch (key)
        {
            case Key.F when modifiers == ModifierKeys.Control:
                e.Handled = true;
                LogSearchBox.Focus();
                LogSearchBox.SelectAll();
                break;

            case Key.W when modifiers == ModifierKeys.Control:
                e.Handled = true;
                CommitUndoExpiry();
                Close();
                break;

            case Key.A when modifiers == ModifierKeys.Control && !typing:
                e.Handled = true;
                LogList.SelectAll();
                break;

            case Key.Up or Key.Down when modifiers is ModifierKeys.None or ModifierKeys.Shift:
                e.Handled = true;
                MoveLogSelection(key == Key.Up ? -1 : +1, modifiers == ModifierKeys.Shift);
                break;

            case Key.Enter when typing:
                // 搜索中回车：落进列表，下一发 Enter 才是复制（同历史页）。
                e.Handled = true;
                LogList.Focus();
                break;

            case Key.Enter:
                e.Handled = true;
                CopyLog(translated: true);
                break;

            case Key.C when none && !typing:
                e.Handled = true;
                CopyLog(translated: true);
                break;

            case Key.O when none && !typing:
                e.Handled = true;
                CopyLog(translated: false);
                break;

            case Key.D or Key.Delete when none && !typing:
                e.Handled = true;
                DeleteLogSelection();
                break;

            case Key.Z when !typing && modifiers is ModifierKeys.None or ModifierKeys.Control:
                e.Handled = true;
                UndoDelete();
                break;

            case Key.Escape:
                e.Handled = true;
                if (LogSearchBox.Text.Length > 0)
                {
                    LogSearchBox.Clear();
                    ReloadLog();
                }

                break;
        }
    }

    private void MoveLogSelection(int step, bool extend)
    {
        var count = LogList.Items.Count;
        if (count == 0)
        {
            return;
        }

        (_logAnchor, _logLead) = TranslationLogSelection.Move(
            _logAnchor, _logLead, LogList.SelectedIndex, step, extend, count);

        _movingLogSelection = true;
        try
        {
            TranslationLogSelection.Select(LogList, _logAnchor, _logLead);
        }
        finally
        {
            _movingLogSelection = false;
        }

        LogList.ScrollIntoView(LogList.Items[_logLead]);
    }

#if DEBUG
    /// <summary>探针命令 translation-log 的管理窗一段：在哪一页、列了几条、计数怎么写；渲一张 PNG。</summary>
    internal string ProbeLogPage(string picture)
    {
        var first = LogList.Items.Count > 0 ? LogList.Items[0] as TranslationLogItem : null;
        var line = FormattableString.Invariant(
            $"library|logPage={_logPageActive}|logTab={LogTab.IsChecked}|items={LogList.Items.Count}|count={LogCountLabel.Text}|historyVisible={HistoryContent.IsVisible}|empty={LogEmpty.IsVisible}|title={Title}|firstMeta={first?.Meta}")
            + Environment.NewLine;

        // 点一下看全文（用户需求 2026-10-10）：单选的那一行展开、结果按 Markdown 排进去；
        // 全选时一行都不展开。
        LogList.SelectedIndex = 0;
        LogList.UpdateLayout();
        var container = LogList.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
        var full = container is null ? null : Tree.FindDescendant<MarkdownBox>(container);
        var single = FormattableString.Invariant(
            $"|single={first?.Expanded}|full={full?.IsVisible}|markdown={full is not null && first is not null && full.Shown == first.Translated}");
        App.RenderToPng(RootGrid, picture);

        var second = LogList.Items.Count > 1 ? LogList.Items[1] as TranslationLogItem : null;
        var singleDrag = second is not null && LogDragItems(second).SequenceEqual([second]);
        LogList.SelectAll();
        LogList.UpdateLayout();
        var expanded = LogList.Items.OfType<TranslationLogItem>().Count(item => item.Expanded);
        var carried = second is null ? [] : LogDragItems(second);
        LogList.UnselectAll();
        LogList.SelectedIndex = 0;
        var multipleDrag = first is not null && second is not null && carried.SequenceEqual([first, second])
            && LogText(carried, true) == first.Translated + Environment.NewLine + Environment.NewLine + second.Translated;

        return line + FormattableString.Invariant($"expand{single}|multi={expanded}") + Environment.NewLine
            + FormattableString.Invariant($"logDrag|single={singleDrag}|multiple={multipleDrag}") + Environment.NewLine;
    }
#endif
}

/// <summary>
/// 翻译记录页方向键选区的纯逻辑（appa03-F001）：与历史页同一套锚点/游标语义——
/// 非扩展 = 单选移动（锚点随行）；Shift = 锚点不动、游标走，选中 = 锚点..游标。
/// 单独拆出来是因为 WPF 的 <c>SelectedItems.Add</c> 不会推进 <c>SelectedIndex</c>，
/// 用 <c>SelectedIndex</c> 当锚点第二次扩选就停在原处。
/// </summary>
internal static class TranslationLogSelection
{
    public static (int Anchor, int Lead) Move(
        int anchor, int lead, int selectedIndex, int step, bool extend, int count)
    {
        if (count <= 0)
        {
            return (-1, -1);
        }

        if (anchor < 0 || lead < 0 || anchor >= count || lead >= count)
        {
            anchor = lead = Math.Clamp(selectedIndex, 0, count - 1);
        }

        if (!extend)
        {
            var next = Math.Clamp(lead + step, 0, count - 1);
            return (next, next);
        }

        return (anchor, Math.Clamp(lead + step, 0, count - 1));
    }

    public static (int Low, int High) Range(int anchor, int lead)
        => (Math.Min(anchor, lead), Math.Max(anchor, lead));

    public static void Select(ListBox list, int anchor, int lead)
    {
        var (low, high) = Range(anchor, lead);
        if (low < 0 || high >= list.Items.Count)
        {
            return;
        }

        list.SelectedItems.Clear();
        for (var i = low; i <= high; i++)
        {
            list.SelectedItems.Add(list.Items[i]);
        }
    }
}

/// <summary>
/// 翻译记录页的一行（只读视图）。收起时原文压成一行、结果至多三行（<see cref="ClampHeight"/>），
/// 结果去掉 Markdown 标记再显示；单独选中时展开（<see cref="Expanded"/>，用户需求 2026-10-10），
/// 原文整段、结果按 Markdown 排。
/// </summary>
internal sealed class TranslationLogItem(TranslationRecord record, string meta, string originalLine, double clampHeight)
    : System.ComponentModel.INotifyPropertyChanged
{
    private bool _expanded;
    private string? _preview;

    public TranslationRecord Record { get; } = record;

    public string Meta { get; } = meta;

    public string OriginalLine { get; } = originalLine;

    public double ClampHeight { get; } = clampHeight;

    public long Id => Record.Id;

    public string Original => Record.Original;

    public string Translated => Record.Translated;

    public string? SelectedText { get; set; }

    /// <summary>收起时的结果：标题、列表、加粗都去掉标记，几行之内读得顺。第一次要时才算。</summary>
    public string TranslatedPreview => _preview ??= MarkdownText.Plain(Record.Translated);

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
            {
                return;
            }

            _expanded = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Expanded)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>两扇窗共用的「清空翻译记录」确认（设置页的「立即清空」与管理窗的「清空全部」）。</summary>
internal static class TranslationLogDialogs
{
    /// <summary>
    /// 不可撤销·全部级（§6.5）：按钮写明条数，默认焦点与 Enter 都落在取消。返回清掉了几条；
    /// 用户没点头、或本来就没有记录时为 0。条目一条不碰。
    /// </summary>
    public static int AskClear(Window owner, EntryStore store)
        => store.ClearTranslationLog((total, kept) =>
        {
            var keptNote = kept > 0 ? $"生词本里的 {kept} 条留着。" : string.Empty;
            return ContentDialog.Show(
                owner,
                "清空翻译记录",
                $"将永久删除 {total} 条翻译记录，无法撤销。{keptNote}剪贴板历史不受影响。",
                new ContentDialogButton("取消", ContentDialogButtonStyle.Standard, IsCancelFocus: true),
                new ContentDialogButton($"清空 {total} 条", ContentDialogButtonStyle.Danger)) == 1;
        });
}
