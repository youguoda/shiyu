#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal sealed class ExpressionFlow(AppShell shell)
{
    internal const string Original = "问题已复现，请勿部署 v2.1";
    internal const string Translation = "Reproduced. Do not deploy v2.1.";
    internal ExpressionBook Book { get; } = shell.Expressions;
    internal StringBuilder Log { get; } = new();
    internal string Stage { get; set; } = "panel";
    internal void Check(string name, bool result) => Log.AppendLine($"{name}={result}");
    internal static void Click(ButtonBase button)
    {
        if (!button.IsVisible || button.ActualWidth <= 0 || !button.IsEnabled) throw new InvalidOperationException();
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    internal static async Task Wait(Func<bool> ready)
    {
        for (var i = 0; i < 150 && !ready(); i++) await Task.Delay(20);
        if (!ready()) throw new TimeoutException();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    internal static async void Run(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard) return;
        var flow = new ExpressionFlow(shell);
        try
        {
            var records = shell.Store.CountTranslationLog();
            await PanelWindow.ProbeExpression(shell, flow);
            await BarWindow.ProbeExpression(shell, flow);
            await LibraryWindow.ProbeExpression(shell, flow);
            await ReverseInputWindow.ProbeExpression(shell, flow);
            flow.Check("noLog", shell.Store.CountTranslationLog() == records);
            await LibraryWindow.ProbeExpressionFromLog(shell, flow);
        }
        catch (Exception failure)
        {
            // expected: report only a stage and type, never source or output text.
            flow.Log.AppendLine($"error={flow.Stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            flow.Log.AppendLine("done");
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "expressions.log"), flow.Log.ToString());
        }
    }
}

public partial class PanelWindow
{
    internal static async Task ProbeExpression(AppShell shell, ExpressionFlow flow)
    {
        var held = new HeldBackend(ExpressionFlow.Translation, "");
        var panel = new PanelWindow(shell.Hotkeys!, new PasteFixture(), () => held,
            shell.Settings with { AutoCopyTranslation = false, PanelWidth = 420 })
        {
            Expressions = flow.Book,
        };
        try
        {
            var run = panel.TranslateAsync(ExpressionFlow.Original, sourceApp: "fixture");
            panel._foregroundTick!.Stop();
            await held.Partial.Task.WaitAsync(TimeSpan.FromSeconds(4));
            panel.KeepExpression.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            flow.Check("partial", !panel.KeepExpression.IsVisible && flow.Book.Lookup("").Count == 0);
            held.Release.TrySetResult();
            await run;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            flow.Check("explicit", panel.KeepExpression.IsVisible && flow.Book.Lookup("").Count == 0);
            flow.Check("panelFit", panel.ExpressionLabel.IsVisible && panel.CopyButton.IsVisible && panel.EditOutput.IsVisible
                && panel.HintText.ActualWidth >= 42 && panel.KeepExpression.TranslatePoint(
                    new Point(panel.KeepExpression.ActualWidth, 0), panel).X <= panel.ActualWidth);
            ExpressionFlow.Click(panel.KeepExpression);
            panel.KeepExpression.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var pair = flow.Book.Lookup("复现").Single();
            flow.Check("saved", !panel.KeepExpression.IsEnabled && pair.Favorite && pair.Text == ExpressionFlow.Translation
                && pair.Expression is { Original: ExpressionFlow.Original, SourceApp: "fixture" });
        }
        finally
        {
            held.Release.TrySetResult();
            panel.CloseForGood();
        }
    }
}

internal partial class BarWindow
{
    internal static async Task ProbeExpression(AppShell shell, ExpressionFlow flow)
    {
        flow.Stage = "bar";
        var io = new PasteFixture();
        var bar = new BarWindow(shell.Store, shell.Icons, io, new SelectionCapture(io),
            shell.Settings with { BarPinned = true, BarEdgeDock = false, PreviewOnHover = false },
            shell.FileIcons, shell.FileProbe);
        try
        {
            bar.SummonAt(default, BarPlacement.Pointer(new ScreenPoint(120, 120)));
            bar.SearchBox.Text = "复现";
            bar.ApplyFilter();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var card = bar.VisibleRows.Single();
            flow.Check("bar", card.KindText == "双语表达" && card.SearchHits?.Single().Field == "表达原文"
                && card.Text == ExpressionFlow.Translation);
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(bar)!, Environment.TickCount,
                Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            bar.SearchBox.RaiseEvent(enter);
            flow.Check("enter", enter.Handled && io.Value == ExpressionFlow.Translation && io.Pastes == 0);
            bar.PasteEntryTo(card, io, false);
            flow.Check("delivery", io.Pastes == 1 && io.Value == ExpressionFlow.Translation);
            bar.SetSubtype(5);
            bar.SearchBox.Text = "deploy";
            bar.ApplyFilter();
            flow.Check("barFilter", bar.VisibleRows.Single().Id == card.Id && bar._browser.Filter.Expressions == ExpressionFilter.All);
            bar.SetSubtype(6);
            bar.ApplyFilter();
            flow.Check("barTerms", !bar.VisibleRows.Any() && bar.EmptyClear.Visibility == Visibility.Visible);
        }
        finally { bar.Close(); }
    }
}

public partial class LibraryWindow
{
    internal static async Task ProbeExpressionFromLog(AppShell shell, ExpressionFlow flow)
    {
        flow.Stage = "fromLog";
        var store = shell.Store;
        const string original = "请先确认工位 3";
        store.LogTranslation(original, "Check station 3 first.", TranslationOrigin.Panel, "test", DateTimeOffset.UtcNow);
        var window = new LibraryWindow(store, new PasteFixture(), shell.Images, _ => throw new NotSupportedException(),
            shell.Icons, () => shell.Settings) { ShowActivated = false };
        try
        {
            window.Show();
            window.ShowTranslationLogPage();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var button = Visuals(window.LogList).OfType<Button>().Single(b => b.IsVisible && b.Name == "KeepLogExpression");
            flow.Check("logNoAuto", flow.Book.Lookup(original).Count == 0);
            ExpressionFlow.Click(button);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var saved = flow.Book.Lookup(original).Single();
            flow.Check("logSave", saved.Text == "Check station 3 first." && saved.Favorite);
            var editor = new ExpressionEditorWindow(flow.Book, saved) { ShowActivated = false };
            editor.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ExpressionFlow.Click(editor.Forget);
            var asked = editor.IsVisible && flow.Book.CanUse(saved);
            ExpressionFlow.Click(editor.Forget);
            flow.Check("forget", asked && !editor.IsVisible && flow.Book.Lookup(original).Count == 0
                && store.Get(saved.Id) is { Expression: null, Favorite: true, Text: "Check station 3 first." });
            if (editor.IsVisible) ExpressionFlow.Click(editor.Cancel);
        }
        finally { window.Close(); }
    }

    internal static async Task ProbeExpression(AppShell shell, ExpressionFlow flow)
    {
        flow.Stage = "library";
        var io = new PasteFixture();
        var window = new LibraryWindow(shell.Store, io, shell.Images, _ => throw new NotSupportedException(), shell.Icons)
            { Width = 760, ShowActivated = false };
        try
        {
            window.Show();
            window.SetSubtypeFilter(5);
            window.EntryList.SelectedIndex = 0;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Button Action(string label) => Visuals(window.DetailBody).OfType<Button>().Single(button => button.Content as string == label);
            ExpressionFlow.Click(Action("复制原文"));
            flow.Check("library", window._items.Count == 1 && window.DetailPane.IsVisible && io.Value == ExpressionFlow.Original);
            flow.Stage = "edit";
            var handled = window.Dispatcher.InvokeAsync(() =>
            {
                var edit = Application.Current.Windows.OfType<ExpressionEditorWindow>().Single();
                try
                {
                    edit.Original.Text = "上位机";
                    edit.Translation.Text = "Host PC";
                    edit.Term.IsChecked = true;
                    edit.Close();
                    flow.Check("draft", edit.IsVisible && edit.HasUnsavedDraft && App.ModifiedWindowCount() == 1);
                    ExpressionFlow.Click(edit.Save);
                }
                finally
                {
                    if (edit.IsVisible) ExpressionFlow.Click(edit.Cancel);
                }
            }, DispatcherPriority.ContextIdle);
            ExpressionFlow.Click(Action("编辑双语表达…"));
            await handled;
            window.SetSubtypeFilter(6);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            flow.Check("edit", window._items.Single().Expression is { IsTerm: true, Original: "上位机" }
                && flow.Book.Lookup("复现").Count == 0 && flow.Book.Lookup("Host PC").Count == 1);
        }
        finally { window.Close(); }
    }
}

internal partial class ReverseInputWindow
{
    internal static async Task ProbeExpression(AppShell shell, ExpressionFlow flow)
    {
        flow.Stage = "reverse";
        var io = new PasteFixture();
        var calls = 0;
        var window = new ReverseInputWindow(shell.Settings with { AutoCopyTranslation = false, ReverseWidth = 360 },
            () => new WholeTextBackend((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(ExpressionFlow.Translation);
            }), new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { })
            { Expressions = flow.Book, ShowActivated = false };
        void KeyPress(Key key)
        {
            var input = window.LookingUp ? window.LookupQuery : window.InputBox;
            input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        }
        try
        {
            window.OpenAt(new ScreenPoint(180, 180));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            flow.Check("reverseFit", window.LookupButton.IsVisible && window.LookupButton.ActualWidth > 0
                && window.LookupButton.TranslatePoint(default, window).X > 0 && window.HintText.ActualWidth > 0);
            window.InputBox.Text = "pending draft";
            ExpressionFlow.Click(window.LookupButton);
            window.LookupQuery.Text = "old";
            window.LookupQuery.Text = "请确认上位机的连接";
            await ExpressionFlow.Wait(() => window._lookup is null);
            await Task.Delay(360);
            flow.Check("offline", calls == 0 && window.LookupRows.Items.Count == 1
                && window.LookupRows.SelectedItem is Entry { Text: "Host PC" } && io.Writes == 0);
            window.SetLookupComposition(true);
            KeyPress(Key.Enter);
            flow.Check("ime", io.Writes == 0 && window.LookingUp);
            window.SetLookupComposition(false);
            await ExpressionFlow.Wait(() => window._lookup is null);
            foreach (var modifier in new[] { ModifierKeys.Control, ModifierKeys.Shift, ModifierKeys.Alt })
            {
                var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount,
                    Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = window.LookupQuery };
                window.LookupKey(enter, modifier);
            }
            flow.Check("lookupModified", io.Writes == 0 && calls == 0 && window.LookingUp);
            KeyPress(Key.Enter);
            flow.Check("copyTerm", io.Value == "Host PC" && io.Pastes == 0 && calls == 0);
            ExpressionFlow.Click(window.CopySource);
            flow.Check("copySource", io.Value == "上位机");
            KeyPress(Key.Escape);
            flow.Check("return", !window.LookingUp && window.IsVisible && window.InputBox.Text == "pending draft"
                && window.LookupRows.Items.Count == 0 && window.LookupQuery.Text == "" && !window.LookupQuery.CanUndo);
            window.InputBox.Clear();
            var direction = window.DirectionLabel.Text;
            KeyPress(Key.Tab);
            flow.Check("tab", direction != window.DirectionLabel.Text && calls == 0);
            window.InputBox.Text = ExpressionFlow.Original;
            await ExpressionFlow.Wait(() => window._session.SettledOutput is not null);
            ExpressionFlow.Click(window.KeepExpression);
            flow.Check("reverseSave", flow.Book.Lookup("复现").Single().Text == ExpressionFlow.Translation && calls == 1);
            ExpressionFlow.Click(window.LookupButton);
            window.LookupQuery.Clear();
            await ExpressionFlow.Wait(() => window._lookup is null);
            flow.Check("recent", window.LookupRows.Items.Count == 2 && calls == 1);
            flow.Check("localFit", window.LookupStatus.ActualWidth > 60 && window.CopyExpression.TranslatePoint(
                new Point(window.CopyExpression.ActualWidth, 0), window).X < window.ActualWidth);
            App.RenderToPng(window.LookupHost, Path.Combine(DebugOverrides.ProbeDirectory!, "expressions.png"));
            window.ApplySettings(window._settings with { ReverseWidth = 320, ReverseMaxHeight = 80 });
            await ExpressionFlow.Wait(() => window._lookup is null);
            var bottom = window.CopyExpression.TranslatePoint(new Point(
                window.CopyExpression.ActualWidth, window.CopyExpression.ActualHeight), window);
            flow.Check("shortLookup", window.LookupRows.ActualHeight >= 58 && bottom.Y <= window.ActualHeight
                && bottom.X <= window.ActualWidth && window.CopyExpression.IsEnabled);
            var old = (Entry)window.LookupRows.SelectedItem;
            var writes = io.Writes;
            flow.Book.Forget(old);
            KeyPress(Key.Enter);
            flow.Check("stale", io.Writes == writes && window.LookupRows.Items.Count == 0);
            window.LookupQuery.Text = "上位机";
            KeyPress(Key.Escape);
            await Task.Delay(320);
            // A stored 80 DIP preference is preserved, but the effective cap
            // must still leave the result and paste controls on screen.
            flow.Check("shortReturn", !window.LookingUp && window._userMaxHeight == 80 && window.Width == 320
                && SurfaceLayoutProbes.Inside(window.Shell, window.EnterButton, window.ResultActions, window.OutputScroll)
                && window.OutputDoc.Shown == ExpressionFlow.Translation
                && window.OutputScroll.ViewportHeight + 1 >= TextBlock.GetLineHeight(window.OutputDoc));
            flow.Check("quiet", calls == 1 && io.Pastes == 0 && window._lookup is null && window.LookupRows.Items.Count == 0
                && window._session.SettledOutput == ExpressionFlow.Translation);
        }
        finally { window.CloseForGood(); }
    }
}
#endif
