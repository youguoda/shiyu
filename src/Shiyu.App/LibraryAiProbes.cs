#if DEBUG
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class LibraryWindow
{
    // 只操作隔离库和内存模型。检查结果是用户实际会得到的标签，而非窗口保存的 ID。
    internal static async void ProbeHistoryActions(AppShell shell)
    {
        var log = new StringBuilder();
        var stage = "init";
        void Check(string name, bool ok) => log.AppendLine($"{name}={ok}");
        var store = shell.Store;
        LibraryWindow? window = null;
        try
        {
            var a = store.Append("sample A", "test", DateTimeOffset.UtcNow);
            var b = store.Append("sample B", "test", DateTimeOffset.UtcNow);
            var hidden = store.Append("blocked by app", "KeePassXC", DateTimeOffset.UtcNow);
            var privateText = store.Append("private sample", "test", DateTimeOffset.UtcNow);
            var settings = (shell.Settings with
            {
                BackendBaseUrl = "https://history.invalid/v1", BackendModel = "fixture-model",
                ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^private")],
            }).WithApiKey("fake-only");
            var source = new HistoryAnswer("alpha");
            using var pipeline = new ClipboardPipeline(new SilentMonitor(), store, TimeProvider.System, settings.BuildExclusionPolicy());
            window = new LibraryWindow(store, null!, shell.Images, _ => source, shell.Icons, () => settings, pipeline)
                { ShowActivated = false };
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            void Select(params Entry[] entries)
            {
                window.EntryList.SelectedItems.Clear();
                foreach (var entry in entries)
                    window.EntryList.SelectedItems.Add(window._items.Single(item => item.Id == entry.Id));
            }
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Button ActionButton(string title) => window.DetailBody.Children.OfType<WrapPanel>()
                .SelectMany(row => row.Children.OfType<Button>()).Single(button => Equals(button.Content, title));
            async Task SettleReview()
            {
                for (var i = 0; i < 150 && window._checkingAi is not null; i++) await Task.Delay(20);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            async Task<Button> ReviewButton(string title = "确认发送")
            {
                await SettleReview();
                return Visuals(window.AiReviewHost).OfType<Button>().Single(button =>
                    button.IsVisible && button.IsEnabled && button.ActualWidth > 0
                    && button.Content is string label && label.StartsWith(title, StringComparison.Ordinal));
            }
            async Task Confirm()
            {
                var button = await ReviewButton();
                Click(button);
                Click(button); // a queued second click may not send twice
                await SettleReview();
            }
            string ReviewWords() => string.Join(" ", Visuals(window.AiReviewHost).OfType<TextBlock>().Select(t => t.Text));
            async Task OpenActions()
            {
                Click(window.MoreButton);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var menuAction = Visuals(window._morePopup!.Child).OfType<Button>()
                    .Single(button => AutomationProperties.GetName(button) == "AI 处理");
                Click(menuAction);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            async Task<Button> Suggest()
            {
                window.RunAgent(AgentActionKind.SuggestTags);
                await Confirm();
                for (var attempt = 0; attempt < 100 && window._agentRun?.State == TranslationState.Streaming; attempt++)
                    await Task.Delay(20);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (window._suggestedTagsView is { } list
                    && Tree.FindDescendant<Button>(list) is { IsVisible: true, IsEnabled: true } button
                    && Equals(button.Content, source.Answer)) return button;
                log.AppendLine($"missing:width={window.ActualWidth},pane={window.DetailPane.IsVisible},requested={source.Requests},state={window._agentRun?.State},tags={window._suggestedTagsView?.Items.Count},selected={window.EntryList.SelectedItems.Count}");
                throw new InvalidOperationException("No visible suggestion");
            }

            stage = "review";
            Select(a, b, hidden, privateText);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Click(ActionButton("建议标签"));
            var confirmation = await ReviewButton();
            var review = ReviewWords();
            Check("beforeSend", source.Requests == 0 && confirmation.Content is "确认发送 2 条"
                && review.Contains("history.invalid") && review.Contains("fixture-model") && review.Contains("跳过 2 条")
                && review.Contains("按选中顺序") && !review.Contains("fake-only")
                && !review.Contains(hidden.Text) && !review.Contains(privateText.Text));
            window.StepEscape();
            Click(confirmation);
            await SettleReview();
            Check("dismissSend", source.Requests == 0 && !window.AiReviewHost.IsVisible);

            stage = "unconfigured";
            var baseline = settings;
            settings = new AppSettings();
            window.RefreshAiTarget(settings);
            await OpenActions();
            var disabled = window._aiRows.Count == 5 && window._aiRows.All(button => button.IsVisible && !button.IsEnabled);
            window.CloseAllMenus();
            Check("unconfigured", source.Requests == 0 && disabled && ActionButton("配置自备模型…").IsVisible);
            settings = baseline;
            window.RefreshAiTarget(settings);
            await SettleReview();
            Check("configured", ActionButton("建议标签").IsVisible && source.Requests == 0);

            stage = "selection";
            Select(a);
            window.RunAgent(AgentActionKind.Summarise);
            var previous = await ReviewButton();
            Select(b);
            window.RunAgent(AgentActionKind.Summarise);
            var current = await ReviewButton();
            Click(previous);
            await SettleReview();
            Check("reviewSelection", source.Requests == 0 && current.IsVisible);
            settings = settings with { BackendModel = "different" };
            Click(current);
            await SettleReview();
            Check("reviewTarget", source.Requests == 0 && !window.AiReviewHost.IsVisible);
            settings = baseline;
            window.RunTranslateBatch();
            var staleBatch = await ReviewButton();
            settings = settings with { TargetLanguage = "French" };
            window.RefreshAiTarget(settings);
            Click(staleBatch);
            await SettleReview();
            Check("reviewLanguage", source.Requests == 0 && !window.AiReviewHost.IsVisible);
            settings = baseline;
            window.RunAgent(AgentActionKind.Rewrite);
            var changedRules = await ReviewButton();
            settings = settings with { ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^sample")] };
            Click(changedRules);
            await SettleReview();
            Check("reviewRules", source.Requests == 0 && !window.AiReviewHost.IsVisible);
            settings = baseline;
            Select(privateText, hidden);
            window.RunAgent(AgentActionKind.Rewrite);
            await SettleReview();
            Check("reviewAllSkipped", source.Requests == 0 && !window.AiReviewHost.IsVisible && window.ToastText.Text.Contains("跳过全部 2 条"));
            var removed = store.Append("to remove", "test", DateTimeOffset.UtcNow);
            Select(removed);
            window.RunAgent(AgentActionKind.Rewrite);
            var erased = await ReviewButton();
            window.SelfWrite(() => store.Delete(removed.Id)); // leave a stale UI row
            Click(erased);
            await SettleReview();
            Check("reviewDeleted", source.Requests == 0 && !window.AiReviewHost.IsVisible);
            window.Reload();

            stage = "tag";
            Select(a);
            var suggestion = await Suggest();
            Check("optIn", store.TagsOf(a.Id).Count == 0 && source.Requests == 1);
            Select(b);
            // 旧的 Click 已排队：即便后来收起或禁用了按钮，仍要验证处理器本身拒绝写入。
            Click(suggestion);
            Check("changed", !suggestion.IsEnabled && store.TagsOf(a.Id).Count == 0 && store.TagsOf(b.Id).Count == 0);
            Select(a);
            var actionable = suggestion.IsEnabled;
            Click(suggestion);
            Check("restored", actionable && store.TagsOf(a.Id).SequenceEqual(["alpha"]) && source.Requests == 1);

            Select(a, b, hidden, privateText);
            source = new HistoryAnswer("alpha");
            var mixed = await Suggest();
            var requestOk = source.Request.Contains(a.Text) && source.Request.Contains(b.Text)
                && !source.Request.Contains(hidden.Text) && !source.Request.Contains(privateText.Text);
            Click(mixed);
            Check("mixed", requestOk && store.TagsOf(b.Id).SequenceEqual(["alpha"])
                && store.TagsOf(hidden.Id).Count == 0 && store.TagsOf(privateText.Id).Count == 0);
            Check("count", window.ToastText.Text.Contains("1 条") && window.EntryList.SelectedItems.Count == 4);
            store.RemoveTag(b.Id, "alpha");

            Select(a);
            var first = source = new HistoryAnswer("late", paused: true);
            window.RunAgent(AgentActionKind.SuggestTags);
            await Confirm();
            await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Select(b);
            source = new HistoryAnswer("second");
            var second = await Suggest();
            first.Release.TrySetResult();
            await first.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("replaced", first.Token.IsCancellationRequested && second.IsVisible
                && window._suggestedTagsView?.Items.Cast<string>().SequenceEqual(["second"]) == true);
            Click(suggestion);
            Check("stale", store.TagsOf(b.Id).Count == 0);

            stage = "narrow";
            window.Width = 760;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var pending = source = new HistoryAnswer("not sent");
            await OpenActions();
            var menuItem = window._aiRows.First();
            var menuVisible = menuItem.IsVisible && menuItem.IsEnabled;
            Click(menuItem);
            var fromMenu = await ReviewButton();
            Check("menuReview", menuVisible && fromMenu.IsVisible && pending.Requests == 0 && ReviewWords().Contains("总结"));
            window.ShowTranslationLogPage();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Click(fromMenu);
            window.SwitchPage(log: false);
            await SettleReview();
            Check("reviewPage", pending.Requests == 0 && !window.AiReviewHost.IsVisible);

            var partial = source = new HistoryAnswer("late", paused: true);
            window.RunAgent(AgentActionKind.Summarise);
            await Confirm();
            await partial.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            window.UpdateLayout();
            var stop = ActionButton("停止生成");
            var narrow = window.ActualWidth < DualPaneThreshold && window.DetailPane.IsVisible && stop.IsVisible;
            var uses = store.Get(b.Id)!.UseCount;
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            stop.RaiseEvent(enter);
            Check("buttonKey", !enter.Handled && store.Get(b.Id)!.UseCount == uses);
            Click(stop);
            partial.Release.TrySetResult();
            await partial.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("stop", narrow && partial.Token.IsCancellationRequested && window.AgentOutputTarget() == "partial"
                && !ActionButton("存为条目").IsEnabled && window._agentOutputView?.Text == "partial");
            Click(ActionButton("关闭"));
            Check("narrow", !window.DetailPane.IsVisible && window.EntryList.IsVisible);

            stage = "broken";
            var broken = source = new HistoryAnswer("discard", paused: true, failOn: null, breakAfterPartial: true);
            window.RunAgent(AgentActionKind.Summarise);
            await Confirm();
            await broken.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            broken.Release.TrySetResult();
            await broken.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await SettleReview();
            Check("broken", window._agentRun?.State == TranslationState.Failed && window.AgentOutputTarget() == "partial"
                && window._agentSaveButton?.IsEnabled == false && window._agentTitleView?.Text.Contains("未完成") == true
                && window.DetailPane.IsVisible);
            if (window._agentRun is not null) Click(ActionButton("关闭"));

            stage = "streamRange";
            var growing = source = new HistoryAnswer(" remainder", paused: true);
            window.RunAgent(AgentActionKind.Rewrite);
            await Confirm();
            await growing.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            window._agentOutputView!.Select(1, 3);
            growing.Release.TrySetResult();
            await growing.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await SettleReview();
            Check("streamRange", window._agentOutputView.Text == "partial remainder"
                && window._agentOutputView.SelectedText == "art" && window.AgentOutputTarget() == "art");
            Click(ActionButton("关闭"));

            stage = "batch";
            var total = store.Count();
            var batch = source = new HistoryAnswer("not saved", paused: true);
            Select(a, b);
            window.RunTranslateBatch();
            await Confirm();
            await batch.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            window.UpdateLayout();
            var cancel = window.FindName("CancelTranslationBatch") as Button;
            var canStop = cancel is { IsVisible: true, IsEnabled: true, ActualWidth: > 0 };
            if (canStop) Click(cancel!);
            batch.Release.TrySetResult();
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            Check("batch", canStop && batch.Token.IsCancellationRequested && batch.Requests == 1 && store.Count() == total
                && window._translateBatch is null && !cancel!.IsVisible && window.DeleteButton.IsEnabled);
            var timedOut = source = new HistoryAnswer("unused", timeout: true);
            Select(a, b);
            window.RunTranslateBatch();
            await Confirm();
            await timedOut.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            Check("batchTimeout", !timedOut.Token.IsCancellationRequested && timedOut.Requests == 1
                && window.ToastText.Text.Contains("超时") && window.DeleteButton.IsEnabled
                && window._translateBatch is null && store.Count() == total);
            stage = "retry";
            var linked = store.AppendTranslation("translation", "fixture", DateTimeOffset.UtcNow, a.Id);
            var image = store.Recent(60).First(entry => entry.Kind == EntryKind.Image);
            Select(a, hidden, b, linked, privateText, image);
            window.ReloadPreservingSelection();
            var failing = source = new HistoryAnswer("done", failOn: b.Text);
            window.RunTranslateBatch();
            var approve = await ReviewButton();
            var words = ReviewWords();
            Check("reviewBatch", approve.Content is "确认发送 2 条" && words.Contains("已选 6 条") && words.Contains("跳过 4 条")
                && words.Contains("逐条") && words.Contains("中文") && failing.Requests == 0
                && approve.TranslatePoint(new Point(approve.ActualWidth, 0), window).X <= window.ActualWidth);
            App.RenderToPng(window.AiReviewHost, Path.Combine(DebugOverrides.ProbeDirectory!, "library-ai-review.png"));
            await Confirm();
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            Check("reviewOrder", failing.Bodies.SequenceEqual([a.Text, b.Text]) && store.Count() == total + 2);
            var retry = await ReviewButton("重试失败");
            var next = source = new HistoryAnswer("retry");
            Click(retry);
            var retryConfirmation = await ReviewButton();
            Check("retryReview", next.Requests == 0 && retryConfirmation.Content is "确认发送 1 条"
                && window.SelectedItems().Single().Id == b.Id);
            await Confirm();
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            Check("retryOnly", next.Bodies.SequenceEqual([b.Text]) && store.Count() == total + 3
                && store.Recent(10).Count(row => row.TranslatedFrom == b.Id) == 1);

            stage = "retryPage";
            store.AppendMany(Enumerable.Range(1, 125).Select(i =>
                new NewEntry("old row " + i, "fixture", DateTimeOffset.UtcNow.AddDays(-i))));
            var before = window._browser.Loaded.Count;
            window._browser.LoadMore();
            window.Append(window._browser.Loaded.Skip(before));
            var oldRow = window._items.Last();
            Select(a);
            window.EntryList.SelectedItems.Add(oldRow);
            var beyond = source = new HistoryAnswer("done", failOn: oldRow.Text);
            window.RunTranslateBatch();
            await Confirm();
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            var retryOld = await ReviewButton("重试失败");
            var replay = source = new HistoryAnswer("recovered");
            Click(retryOld);
            await SettleReview();
            var oldReady = replay.Requests == 0 && window.AiReviewHost.IsVisible &&
                window.SelectedItems().SingleOrDefault()?.Id == oldRow.Id;
            if (oldReady) await Confirm();
            for (var i = 0; i < 100 && window._translateBatch is not null; i++) await Task.Delay(20);
            Check("retryPage", oldReady && beyond.Bodies.SequenceEqual([a.Text, oldRow.Text]) && replay.Bodies.SequenceEqual([oldRow.Text]));
            Select(b);

            stage = "close";
            var closing = source = new HistoryAnswer("closed", paused: true);
            window.RunAgent(AgentActionKind.Summarise);
            await Confirm();
            await closing.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Click(ActionButton("关闭"));
            closing.Release.TrySetResult();
            await closing.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check("close", closing.Token.IsCancellationRequested && window._agentRun is null);

            var exit = source = new HistoryAnswer("exit", paused: true);
            window.RunAgent(AgentActionKind.Rewrite);
            await Confirm();
            await exit.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            window.Close();
            exit.Release.TrySetResult();
            await exit.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check("exit", exit.Token.IsCancellationRequested);
        }
        catch (Exception failure)
        {
            // expected: 脚本将报错和缺失步骤判为失败，日志不含模型正文。
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            if (window?.IsVisible == true) window.Close();
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "library-ai.log"), log.ToString());
        }
    }

    private sealed class SilentMonitor : IClipboardMonitor
    {
        public event Action<ClipboardSnapshot>? Changed { add { } remove { } }
    }

    private sealed class HistoryAnswer(string answer, bool paused = false, bool timeout = false, string? failOn = null,
        bool breakAfterPartial = false) : IStreamingModel
    {
        internal string Answer => answer;
        internal int Requests { get; private set; }
        internal string Request { get; private set; } = string.Empty;
        internal List<string> Bodies { get; } = [];
        internal CancellationToken Token { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> StreamAsync(ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellation)
        {
            Requests++;
            Request = request.UserContent;
            Bodies.Add(request.UserContent);
            Token = cancellation;
            Started.TrySetResult();
            try
            {
                // 即使调用方取消也故意返回，模拟已在队列里的尾片。
                if (paused)
                {
                    yield return "partial";
                    await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                else await Task.Yield();
                if (timeout) throw new TaskCanceledException();
                if (breakAfterPartial || request.UserContent == failOn) throw new TranslationFailedException("fixture");
                yield return answer;
            }
            finally
            {
                Ended.TrySetResult();
            }
        }
    }
}
#endif
