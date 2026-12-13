#if DEBUG
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal sealed class EditorFlow
{
    internal const string Raw = "**alpha** rate limit. More text.";
    internal const string Selected = "rate limit";
    internal PasteFixture Clipboard { get; } = new();
    internal AppSettings Settings { get; } = new AppSettings
        { BackendBaseUrl = "https://editor.invalid", BackendModel = "fixture", AutoCopyTranslation = false }.WithApiKey("fake-only");
    private ExclusionPolicy _exclusions = new();
    private readonly ConcurrentQueue<string> _sent = new();
    internal ResultEditorWindow.Actions Actions => new(text => Clipboard.SetText(text), () => _exclusions,
        () => Settings, _ => new StreamingModelAdapter(Explain), () => { });

    private async IAsyncEnumerable<string> Explain(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
    {
        _sent.Enqueue(request.UserContent);
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        yield return "local explanation";
    }
    internal StringBuilder Log { get; } = new();
    internal string Stage { get; set; } = "start";
    internal void Check(string step, bool ok) => Log.AppendLine($"{step}={ok}");
    internal static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    internal static async Task Settle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    internal static void Select(MarkdownBox box, string value)
    {
        var run = box.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Run>())
            .First(r => r.Text.Contains(value, StringComparison.Ordinal));
        var first = run.ContentStart.GetPositionAtOffset(run.Text.IndexOf(value, StringComparison.Ordinal));
        box.Selection.Select(first, first.GetPositionAtOffset(value.Length));
    }

    internal async Task Edit(string step, ButtonBase button, string expected, string? blockSource = null)
    {
        Stage = step;
        if (!button.IsVisible || !button.IsEnabled || button.ActualWidth <= 0) throw new InvalidOperationException();
        var before = _sent.Count;
        Click(button);
        await Settle();
        var editor = Application.Current.Windows.OfType<ResultEditorWindow>().Single();
        try
        {
            var intact = _sent.Count == before && editor.Editor.Text == expected;
            if (blockSource is not null)
            {
                _exclusions = new ExclusionPolicy([ExclusionRule.ForSourceApp(blockSource)]);
                Click(editor.Explain);
                await Settle();
                intact &= _sent.Count == before && editor.Status.Text.Contains("未发送") && editor.Editor.Text == expected;
                _exclusions = new ExclusionPolicy();
            }
            Click(editor.Copy);
            intact &= Clipboard.Value == expected;
            if (string.IsNullOrWhiteSpace(expected))
            {
                intact &= !editor.Explain.IsEnabled && _sent.Count == before;
            }
            else
            {
                Click(editor.Explain);
                for (var i = 0; i < 150 && editor.Editor.IsReadOnly; i++) await Task.Delay(20);
                intact &= editor.Editor.Text == "local explanation" && _sent.Count == before + 1 && _sent.Last() == expected;
                Click(editor.Previous);
                await Settle();
                intact &= editor.Editor.Text == expected && _sent.Count == before + 1;
            }
            Check(step, intact);
            editor.Editor.Text = "local edit only";
        }
        finally
        {
            editor.ProbeCloseDiscard();
            await Settle();
        }
    }
}

public partial class App
{
    private static async void ProbeEditorFlow(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard) return;
        var flow = new EditorFlow();
        var original = shell.EditorActions;
        try
        {
            shell.EditorActions = flow.Actions;
            await LibraryWindow.ProbeEditorFlow(shell, flow);
            var rows = shell.Store.Count();
            var logs = shell.Store.CountTranslationLog();
            await PreviewWindow.ProbeEditorFlow(shell, flow);
            await PanelWindow.ProbeEditorFlow(flow);
            await ReverseInputWindow.ProbeEditorFlow(flow);
            flow.Check("noPaste", flow.Clipboard.Pastes == 0);
            flow.Check("noStore", shell.Store.Count() == rows && shell.Store.CountTranslationLog() == logs);
        }
        catch (Exception failure)
        {
            // expected: only the failed stage and exception type go to the isolated log.
            flow.Log.AppendLine($"error={flow.Stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            shell.EditorActions = original;
            foreach (var editor in Current.Windows.OfType<ResultEditorWindow>().ToArray()) editor.ProbeCloseDiscard();
            flow.Log.AppendLine("done");
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "editor-flow.log"), flow.Log.ToString());
        }
    }
}

public partial class LibraryWindow
{
    internal static async Task ProbeEditorFlow(AppShell shell, EditorFlow flow)
    {
        flow.Stage = "log";
        var store = shell.Store;
        var at = DateTimeOffset.UtcNow;
        var a = store.Append("only rate limit here", "source-a", at);
        var b = store.Append("second source", "source-b", at);
        store.LogTranslation("another", "older answer", TranslationOrigin.ReverseInput, "fixture", at.AddSeconds(-10));
        store.LogTranslation("source", EditorFlow.Raw, TranslationOrigin.Panel, "fixture", at);
        var count = store.Count();
        var logs = store.CountTranslationLog();
        var model = new HistoryAnswer("answer from several sources");
        var window = new LibraryWindow(store, flow.Clipboard, shell.Images,
            _ => model, shell.Icons, () => flow.Settings) { ShowActivated = false };
        try
        {
            window.Show();
            window.ShowTranslationLogPage();
            await EditorFlow.Settle();
            var row = (FrameworkElement)window.LogList.ItemContainerGenerator.ContainerFromIndex(0);
            var box = Tree.FindDescendant<MarkdownBox>(row)!;
            flow.Check("logSelectable", box.IsVisible && box.IsHitTestVisible && box.Focusable && box.IsReadOnly);
            EditorFlow.Select(box, EditorFlow.Selected);
            // PreviewMouseLeftButtonDown is a direct event; route the mouse
            // tunnel so WPF promotes it on each ancestor, including LogList.
            var presses = 0;
            window.LogList.PreviewMouseLeftButtonDown += (_, _) => presses++;
            var press = new MouseButtonEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            box.RaiseEvent(press);
            flow.Check("textNotDrag", presses == 1 && window._logDrag is null);
            var label = Visuals(row).OfType<TextBlock>().First(block => block.IsVisible && block.Text == "source");
            label.RaiseEvent(new MouseButtonEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
            flow.Log.AppendLine($"row|presses={presses}|grip={DragGrip.IsGrip(label, window.LogList)}|tracked={window._logDrag.HasValue}");
            flow.Check("rowDrag", presses == 2 && window._logDrag is { } drag && drag.Items.Count == 1
                && LogText(drag.Items, translated: true) == EditorFlow.Raw);
            window._logDrag = null;
            EditorFlow.Click(window.LogCopyButton);
            flow.Check("logCopy", flow.Clipboard.Value == EditorFlow.Selected);
            var delete = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Delete) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            box.RaiseEvent(delete);
            flow.Check("logKeys", store.CountTranslationLog() == logs && box.Selection.Text == EditorFlow.Selected);
            await flow.Edit("logSelection", window.LogEditButton, EditorFlow.Selected);
            EditorFlow.Select(box, " ");
            await flow.Edit("logWhitespace", window.LogEditButton, " ");
            box.Selection.Select(box.Document.ContentStart, box.Document.ContentStart);
            await flow.Edit("logRaw", window.LogEditButton, EditorFlow.Raw);
            EditorFlow.Select(box, EditorFlow.Selected);
            window.LogList.SelectedItems.Add(window.LogList.Items[1]);
            await EditorFlow.Settle();
            await flow.Edit("logMulti", window.LogEditButton, EditorFlow.Raw + Environment.NewLine + Environment.NewLine + "older answer");
            window.LogList.SelectedItems.Clear();
            window.LogList.SelectedIndex = 0;
            await EditorFlow.Settle();
            EditorFlow.Click(window.LogCopyButton);
            flow.Check("logReset", flow.Clipboard.Value == EditorFlow.Raw);
            flow.Check("logUnchanged", store.TranslationLog().First().Translated == EditorFlow.Raw);

            flow.Stage = "history";
            window.SwitchPage(log: false);
            window.EntryList.SelectedItem = window._items.Single(row => row.Id == a.Id);
            await EditorFlow.Settle();
            var text = window.DetailBody.Children.OfType<TextBox>().First();
            text.Select(5, EditorFlow.Selected.Length);
            var edit = window.DetailBody.Children.OfType<Button>().Single(button => button.Content is "编辑与解释…");
            await flow.Edit("historySelection", edit, EditorFlow.Selected, a.SourceApp);
            window.EntryList.SelectedItems.Add(window._items.Single(row => row.Id == b.Id));
            window.RunAgent(AgentActionKind.Summarise);
            for (var i = 0; i < 100 && window._checkingAi is not null; i++) await Task.Delay(20);
            await EditorFlow.Settle();
            EditorFlow.Click(Visuals(window.AiReviewHost).OfType<Button>().Single(button => button.Content is "确认发送 2 条"));
            await model.Ended.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await EditorFlow.Settle();
            window._agentOutputView!.Select(12, 7);
            var editAnswer = Visuals(window.DetailBody).OfType<Button>().Single(button => button.Content is "编辑与解释…");
            await flow.Edit("historyAnswer", editAnswer, "several", b.SourceApp);
            flow.Check("historyUnchanged", store.Count() == count && store.Get(a.Id)?.Text == a.Text
                && store.CountTranslationLog() == logs && window._agentOutputView.Text == model.Answer && model.Requests == 1);
        }
        finally { window.Close(); }
    }
}

internal partial class PreviewWindow
{
    internal static async Task ProbeEditorFlow(AppShell shell, EditorFlow flow)
    {
        flow.Stage = "pin";
        var panel = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
        try
        {
            var source = new BarCard { Id = 21, Kind = EntryKind.Text, SourceApp = "pin-source", Text = "source text" };
            panel.ShowFor(source, new ScreenRect(100, 100, 300, 200), false, ZBand.Topmost);
            panel.ProbeClickPin();
            panel.EditHost.Text = "only rate limit here";
            panel.EditHost.Select(5, EditorFlow.Selected.Length);
            await EditorFlow.Settle();
            await flow.Edit("pinned", panel.EditResultButton, EditorFlow.Selected, source.SourceApp);
            flow.Check("pinIntact", panel.IsPinned && panel.HasEditedText && panel.EditHost.Text == "only rate limit here"
                && source.Text == "source text");
        }
        finally
        {
            panel.EditHost.Text = "source text";
            panel.Close();
        }
    }
}

public partial class PanelWindow
{
    internal static async Task ProbeEditorFlow(EditorFlow flow)
    {
        flow.Stage = "sentence";
        var held = new HeldBackend("First. ", "Second.");
        var panel = new PanelWindow(() => throw new NotSupportedException(), flow.Clipboard, () => held,
            new AppSettings { AutoCopyTranslation = false });
        try
        {
            var run = panel.TranslateAsync("One. Two.", sourceApp: "panel-source");
            panel._foregroundTick!.Stop();
            await held.Partial.Task.WaitAsync(TimeSpan.FromSeconds(3));
            panel.SentenceSegment.IsChecked = true;
            await EditorFlow.Settle();
            var pending = Tree.FindDescendant<TextBox>(panel.SentencePairs)!;
            pending.Select(0, 5);
            held.Release.TrySetResult();
            await run;
            await EditorFlow.Settle();
            flow.Check("paired", panel.SentencePairs.IsVisible && panel.SentencePairs.Items.Count == 2);
            var first = Tree.FindDescendant<TextBox>(panel.SentencePairs)!;
            flow.Check("pairRetained", first.SelectedText == "First" && panel.SelectedOutput == "First");
            first.Select(0, 5);
            EditorFlow.Click(panel.CopyButton);
            flow.Check("pairCopy", flow.Clipboard.Value == "First");
            flow.Check("pairSpeech", panel.SpeechTarget == "First");
            await flow.Edit("pairSelection", panel.EditOutput, "First", "panel-source");
            var firstRow = panel.SentencePairs.Items[0];
            panel.RenderSentencePairs("First updated. Second.");
            await EditorFlow.Settle();
            flow.Check("pairStable", ReferenceEquals(firstRow, panel.SentencePairs.Items[0])
                && ReferenceEquals(first, Tree.FindDescendant<TextBox>(panel.SentencePairs))
                && first.Text == "First updated.");
            flow.Check("pairTail", panel.SelectedOutput == "First");
            panel.RenderSentencePairs("Replaced. Second.");
            await EditorFlow.Settle();
            flow.Check("pairInvalid", panel.SelectedOutput == "");
            first.Select(0, 8);
            EditorFlow.Click(panel.CopyButton);
            flow.Check("pairReplaced", flow.Clipboard.Value == "Replaced" && panel.SelectedOutput == "Replaced");
            panel.WholeSegment.IsChecked = true;
            await EditorFlow.Settle();
            flow.Check("whole", panel.TranslatedText.IsVisible && panel.TranslatedText.Shown == "First. Second."
                && !panel.TranslatedText.Streaming);
            EditorFlow.Select(panel.TranslatedText, "Second");
            await flow.Edit("panelSelection", panel.EditOutput, "Second", "panel-source");
            flow.Check("panelIntact", panel._session?.Text == "First. Second.");

            flow.Stage = "sentenceSlices";
            static string Paragraph(string prefix)
                => string.Join(" ", Enumerable.Range(1, 40).Select(i => $"{prefix} {i}."));
            held = new HeldBackend(Paragraph("First"), "");
            held.Release.TrySetResult();
            var many = panel.TranslateAsync(Paragraph("Source"));
            panel._foregroundTick!.Stop();
            await many;
            panel.SentenceSegment.IsChecked = true;
            flow.Check("pairYield", panel._pendingPairs is not null && panel.SentencePairs.Items.Count is > 0 and < 40);
            await EditorFlow.Settle();
            panel.RenderSentencePairs(Paragraph("Old"));
            var stale = panel._pendingPairs;
            panel.RenderSentencePairs(Paragraph("Fresh"));
            var last = Descendants(panel.SentencePairs).OfType<TextBox>().Last();
            last.Select(6, 2);
            await EditorFlow.Settle();
            flow.Check("pairLatest", stale?.Status == DispatcherOperationStatus.Aborted && panel._pendingPairs is null
                && Descendants(panel.SentencePairs).OfType<TextBox>().Select(b => b.Text)
                    .SequenceEqual(Enumerable.Range(1, 40).Select(i => $"Fresh {i}.")));
            flow.Check("pairMidSelection", panel.SelectedOutput == "40" && last.SelectedText == "40");
            panel.RenderSentencePairs("Only.");
            await EditorFlow.Settle();
            var before = flow.Clipboard.Writes;
            EditorFlow.Click(panel.CopyButton);
            flow.Check("pairRemoved", panel.SentencePairs.Items.Count == 1 && panel.SelectedOutput == ""
                && flow.Clipboard.Writes == before);
            panel.RenderSentencePairs(Paragraph("Obsolete"));
            var cancelled = panel._pendingPairs;
            panel.WholeSegment.IsChecked = true;
            await EditorFlow.Settle();
            flow.Check("pairCancelled", cancelled?.Status == DispatcherOperationStatus.Aborted
                && panel.SentencePairs.Items.Count == 0 && panel.TranslatedText.Shown == Paragraph("First"));

            flow.Stage = "streamSelection";
            held = new HeldBackend("Before **alpha** rate limit", " additional words.");
            var streaming = panel.TranslateAsync("different input");
            panel._foregroundTick!.Stop();
            await held.Partial.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 100 && !panel.TranslatedText.Shown.EndsWith(EditorFlow.Selected); i++) await Task.Delay(20);
            EditorFlow.Select(panel.TranslatedText, EditorFlow.Selected);
            held.Release.TrySetResult();
            await streaming;
            await EditorFlow.Settle();
            flow.Check("streamRetained", panel.TranslatedText.Selection.Text == EditorFlow.Selected);
            await flow.Edit("streamSelection", panel.EditOutput, EditorFlow.Selected);
            var doc = panel.TranslatedText;
            doc.ResetSelection();
            flow.Check("plainSpeech", panel.SpeechTarget == "Before alpha rate limit additional words."
                && panel._session?.Text == "Before **alpha** rate limit additional words.");
            doc.Clear();
            doc.Show("a text choice", true);
            EditorFlow.Select(doc, "choice");
            doc.Show("different replacement", false);
            var writes = flow.Clipboard.Writes;
            EditorFlow.Click(panel.CopyButton);
            EditorFlow.Click(panel.EditOutput);
            flow.Check("lostRange", string.IsNullOrEmpty(doc.EditableText) && panel.SelectedOutput == ""
                && panel.SpeechTarget == "" && writes == flow.Clipboard.Writes
                && !Application.Current.Windows.OfType<ResultEditorWindow>().Any());
            doc.Clear();
            doc.Show("keep this choice", true);
            EditorFlow.Select(doc, "choice");
            doc.Show("", true);
            doc.Show("different after empty", false);
            EditorFlow.Click(panel.CopyButton);
            EditorFlow.Click(panel.EditOutput);
            flow.Check("emptyRange", panel.SelectedOutput == "" && panel.SpeechTarget == ""
                && writes == flow.Clipboard.Writes && !Application.Current.Windows.OfType<ResultEditorWindow>().Any());
        }
        finally
        {
            held.Release.TrySetResult();
            panel.Dismiss();
            panel.Close();
        }
    }
}

internal partial class ReverseInputWindow
{
    internal static async Task ProbeEditorFlow(EditorFlow flow)
    {
        flow.Stage = "readBack";
        var io = flow.Clipboard;
        var window = new ReverseInputWindow(new AppSettings(), () => new DebugFakeBackend(),
            new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { }) { ShowActivated = false };
        try
        {
            window.Apply(window._session.Open(PromptTemplates.Standard));
            window.Show();
            window._session.TextChanged("reverse sample");
            var start = window._session.Enter().Run!;
            var longText = string.Join("\n\n", Enumerable.Range(1, 50).Select(i => $"row {i}"));
            window.Apply(window._session.Partial(start.Seq, longText));
            await EditorFlow.Settle();
            window.OutputScroll.ScrollToTop();
            await EditorFlow.Settle();
            var scrollable = window.OutputScroll.ScrollableHeight > 200;
            window.Apply(window._session.Partial(start.Seq, longText + "\n\nnew line"));
            await EditorFlow.Settle();
            flow.Check("readBack", scrollable && window.OutputScroll.VerticalOffset < 2);
            window.OutputScroll.ScrollToEnd();
            await EditorFlow.Settle();
            window.Apply(window._session.Partial(start.Seq, longText + "\n\nnew line\n\nanother line"));
            await EditorFlow.Settle();
            flow.Check("follow", Math.Abs(window.OutputScroll.ScrollableHeight - window.OutputScroll.VerticalOffset) <= 2);
            // Use a new debounced session: no Enter, target restoration or real paste.
            window.Apply(window._session.Open(PromptTemplates.Standard));
            window.InputBox.Text = EditorFlow.Raw;
            for (var i = 0; i < 100 && window._session.SettledOutput is null; i++) await Task.Delay(30);
            await EditorFlow.Settle();
            var output = window._session.SettledOutput;
            var target = window._returnTo = new ForegroundWindow(103);
            EditorFlow.Select(window.OutputDoc, EditorFlow.Selected);
            var edit = window.ResultActions.Children.OfType<ButtonBase>().Single(button => button.Content is "编辑 / 解释");
            await flow.Edit("reverse", edit, EditorFlow.Selected);
            flow.Check("reverseIntact", window.InputBox.Text == EditorFlow.Raw && window._session.SettledOutput == output
                && window._returnTo == target && !window._session.WantCommit);
        }
        finally
        {
            window._returnTo = default;
            window.CloseForGood();
        }
    }
}
#endif
