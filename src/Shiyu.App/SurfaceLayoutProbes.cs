#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

// The layout matrix runs entirely in a probe process. No desktop input, speech,
// real model, clipboard writer, Windows personalization or system hotkeys.
internal static class SurfaceLayoutProbes
{
    internal static Rect Bounds(FrameworkElement child, UIElement root)
        => new(child.TranslatePoint(default, root), child.RenderSize);

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child))
            {
                yield return deeper;
            }
        }
    }

    internal static void Note(StringBuilder log, FrameworkElement host, params FrameworkElement[] controls)
    {
        foreach (var control in controls)
        {
            var r = Bounds(control, host);
            log.AppendLine(FormattableString.Invariant(
                $"rect|{control.Name}|{control.IsVisible}|host={host.ActualWidth:F0}x{host.ActualHeight:F0}|xy={r.X:F0},{r.Y:F0}|wh={r.Width:F0}x{r.Height:F0}|inside={Inside(host, control)}"));
        }
    }

    internal static bool Fits(FrameworkElement child, FrameworkElement host, bool horizontalOnly = false)
    {
        if (!child.IsVisible || child.ActualWidth < 1 || child.ActualHeight < 1) return false;
        var r = Bounds(child, host);
        return r.Left >= -1 && r.Right <= host.ActualWidth + 1
            && (horizontalOnly || r.Top >= -1 && r.Bottom <= host.ActualHeight + 1);
    }

    internal static bool Inside(FrameworkElement host, params FrameworkElement[] controls)
    {
        foreach (var control in controls)
        {
            if (!Fits(control, host)) return false;
            for (DependencyObject? p = control; p is Visual v && p != host; p = VisualTreeHelper.GetParent(p))
            {
                var clip = VisualTreeHelper.GetClip(v);
                if (clip is null || p is not UIElement element) continue;
                var area = clip.Bounds;
                if (area.IsEmpty) return false;
                area.Inflate(1, 1);
                if (!area.Contains(Bounds(control, element))) return false;
            }
        }
        return true;
    }

    internal static async Task Settle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    internal static bool PreviewKey(UIElement source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        source.RaiseEvent(args);
        return args.Handled;
    }

    internal static async void Run(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        var stage = "create";
        var io = new PasteFixture();
        var at = DateTimeOffset.UtcNow;
        using var store = EntryStore.Open(":memory:");
        var data = new AppSettings
        {
            BarPinned = true, BarWidth = 320, BarHeight = 360, ShowSourceIcons = false, PreviewOnHover = false,
            PanelWidth = 360, ReverseWidth = 320, ReverseMaxHeight = 80, AutoCopyTranslation = false,
            SourceLanguage = "Spanish", TargetLanguage = "German", Theme = AppTheme.Light,
        };
        var preferences = new SettingsStore(data);
        preferences.Changed += current => shell.Theme.ApplyContentSize(current.ContentFontSize);
        SettingsWindow? settings = null;
        BarWindow? bar = null;
        LibraryWindow? library = null;
        PreviewWindow? preview = null;
        ReverseInputWindow? reverse = null;
        PanelWindow? panel = null;
        const string sample = "周五开会 10:30";
        try
        {
            var record = store.Append(sample, null, at);
            store.AddTag(record.Id, "周五的发布验收工作组");
            store.LogTranslation("See you on Friday.", sample, TranslationOrigin.Panel, "standard", at);
            var book = new ExpressionBook(store, () => new ExclusionPolicy(), TimeProvider.System);
            settings = new SettingsWindow(preferences) { ShowActivated = false, Width = 640, Height = 500 };
            settings.Show();
            settings.JumpToItem("look.content-size");
            bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), data, shell.FileIcons, shell.FileProbe)
                { ShowActivated = false };
            bar.Show();
            bar.ProbeSearchOrder("周五");
            library = new LibraryWindow(store, io, shell.Images, _ => throw new NotSupportedException(),
                shell.Icons, () => data) { Width = 720, Height = 480, ShowActivated = false };
            library.Show();
            library.EntryList.SelectedIndex = 0;
            await Settle();
            log.AppendLine($"history={Inside(library.HistoryCommands, library.CopyButton, library.PinButton, library.TagButton, library.MoreButton)}");
            library.ShowTranslationLogPage();
            preview = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
            preview.ShowFor(new BarCard { Id = 1, Kind = EntryKind.Text, Text = sample },
                new ScreenRect(100, 100, 290, 210), false, ZBand.Topmost);
            preview.ProbeClickPin();
            stage = "translation";
            panel = new PanelWindow(shell.Hotkeys!, io, () => new WholeTextBackend((_, _) => Task.FromResult(sample)),
                data, (_, _) => TranslationSave.Saved) { Expressions = book };
            await panel.ProbeSurfaceStart();
            reverse = new ReverseInputWindow(data, () => new WholeTextBackend((_, _) => Task.FromResult("Friday at 10:30.")),
                new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { })
                { ShowActivated = false, Expressions = book };
            await reverse.ProbeSurfaceStart();
            await Settle();
            // Independent expected values, not computed with the ramp under test.
            int[] heights = [24, 28, 31, 34, 38];
            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
            {
                shell.Theme.Apply(theme);
                foreach (var index in new[] { 0, 1, 2, 3, 4 })
                {
                    var size = 14 + index * 2;
                    stage = $"{theme}{size}";
                    settings.ProbeChooseSize(index);
                    await Settle();
                    void Check(string name, bool ok) => log.AppendLine($"{stage}.{name}={ok}");
                    Check("theme", ThemeManager.CurrentIsDark == (theme == AppTheme.Dark)
                        && (int)preferences.Current.ContentFontSize == index);
                    Check("sample", settings.ProbeSample(size, heights[index]));
                    if (stage == "Dark22")
                    {
                        App.RenderToPng(reverse.Shell, Path.Combine(directory, "reverse-compact.png"));
                        settings.ProbeRenderSample(directory);
                    }
                    var card = Tree.FindDescendant<EntryBodyText>(bar.Cards);
                    Check("bar", card is { IsVisible: true } && card.FontSize == size && card.LineHeight == heights[index]
                        && bar.SearchBox.FontSize == 14 && Inside(bar.Shell, bar.SearchBox, bar.SettingsButton, bar.PinToggle));
                    Check("filters", Inside(bar.Shell, bar.SubtypeButton, bar.TagFilter, bar.ClearFilters));
                    Check("preview", preview.IsPinned && preview.EditHost.FontSize == size
                        && preview.EditHost.ActualHeight >= size + 6 && Inside(preview.Root, preview.EditHost,
                            preview.PinButton, preview.EditResultButton, preview.ActionRow));
                    Check("panel", panel.TranslatedText.FontSize == size && panel.TranslatedText.Shown == sample
                        && Inside(panel.Shell, panel.CopyButton, panel.EditOutput, panel.SaveButton, panel.KeepExpression));
                    Check("panelHeading", Inside(panel.Shell, panel.SwapButton, panel.TemplateButton, panel.WholeSegment,
                        panel.SentenceSegment, panel.PinButton, panel.CloseButton));
                    Check("reverse", reverse.InputBox.FontSize == size - 2 && reverse.OutputDoc.FontSize == size - 2
                        && reverse.OutputDoc.Shown == "Friday at 10:30." && Inside(reverse.Shell, reverse.InputBox,
                            reverse.LookupButton, reverse.PinButton, reverse.EnterButton));
                    Check("reverseActions", Inside(reverse.Shell, reverse.ResultActions, reverse.KeepExpression)
                        && reverse.OutputScroll.ActualHeight >= size + 4);
                    var output = Tree.FindDescendant<MarkdownBox>(library.LogList);
                    Check("library", output is { IsVisible: true } && output.FontSize == size
                        && Inside(library.LogCommands, library.LogCopyButton, library.LogCopyOriginalButton, library.LogEditButton,
                            library.LogVocabularyButton, library.LogClearButton, library.LogExportButton));
                    Check("logNames", new[] { library.LogCopyButton, library.LogCopyOriginalButton, library.LogDeleteButton,
                        library.LogVocabularyButton, library.LogClearButton, library.LogExportButton }
                        .All(b => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(b))));
                }
            }
            stage = "extras";
            Note(log, bar.Shell, bar.KindChips, bar.FavoriteHost, bar.TagFilter, bar.SubtypeButton, bar.ClearFilters);
            Note(log, panel.Shell, panel.SourceLabel, panel.SwapButton, panel.TargetLabel, panel.TemplateButton, panel.WholeSegment,
                panel.SentenceSegment, panel.PinButton, panel.CloseButton, panel.HintText);
            Note(log, reverse.Shell, reverse.InputBox, reverse.OutputScroll, reverse.HintText, reverse.LookupButton,
                reverse.TemplateChip, reverse.EnterButton, reverse.ResultActions);
            await bar.ProbeSurfaceExtras(log);
            Backdrop.DegradeShell(panel.Shell);
            Backdrop.DegradeShell(reverse.Shell);
            await Settle();
            log.AppendLine($"fallbackPanel={Inside(panel.Shell, panel.CloseButton, panel.SaveButton, panel.CopyButton, panel.KeepExpression)}");
            log.AppendLine($"fallbackReverse={Inside(reverse.Shell, reverse.OutputScroll, reverse.ResultActions, reverse.EnterButton)}");
            await panel.ProbeSurfaceExtras(log);
            await reverse.ProbeSurfaceExtras(log);
            await preview.ProbeSurfaceDraft(log);
            await settings.ProbeSurfaceExtras(log);
            await ProbeConfirmation(log);
            var countBeforeKeys = store.CountTranslationLog();
            SurfaceLayoutProbes.PreviewKey(library.LogCopyButton, Key.Delete);
            log.AppendLine($"logButton={countBeforeKeys == 1 && store.CountTranslationLog() == countBeforeKeys}");
            await bar.ProbeSurfaceCommands(log);
            log.AppendLine($"untouched={io.Writes == 0 && io.Pastes == 0 && store.Count() == 1 && store.CountTranslationLog() == 1}");
        }
        catch (Exception failure)
        {
            // expected: report a failing stage without exporting any input or settings.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            reverse?.CloseForGood();
            panel?.CloseForGood();
            if (preview is not null)
            {
                preview.EditHost.Text = sample;
                preview.Close();
            }
            library?.Close();
            bar?.Close();
            settings?.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(directory, "ui-layout.log"), log.ToString());
        }
    }

    private static async Task ProbeConfirmation(StringBuilder log)
    {
        var owner = new Window { Width = 380, Height = 330, ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        try
        {
            var inspect = owner.Dispatcher.InvokeAsync(() =>
            {
                var dialog = owner.OwnedWindows.OfType<Window>().Single();
                try
                {
                    var buttons = FindButtons(dialog).ToList();
                    log.AppendLine($"dialog={buttons.Count == 3 && buttons.All(b => Inside(dialog, b))}");
                    var scroll = Tree.FindDescendant<ScrollViewer>(dialog);
                    log.AppendLine($"scroll={scroll is { IsVisible: true, ScrollableHeight: > 0, ViewportHeight: > 30 }}");
                    log.AppendLine($"safeFocus={Equals((FocusManager.GetFocusedElement(dialog) as Button)?.Content, "取消")}");
                    dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!,
                        Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            var answer = ContentDialog.Show(owner, "清除选中的记录", string.Concat(Enumerable.Repeat("此操作无法撤销。", 45)),
                new("取消", IsCancelFocus: true), new("仅清除未收藏的记录"), new("清除 12345 条", ContentDialogButtonStyle.Danger));
            await inspect;
            log.AppendLine($"escape={answer is null}");
        }
        finally { owner.Close(); }
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b) yield return b;
            else foreach (var other in FindButtons(child)) yield return other;
        }
    }
}

internal partial class BarWindow
{
    internal async Task ProbeSurfaceCommands(StringBuilder log)
    {
        var query = SearchBox.Text;
        var original = _selected?.Id;
        var f6 = SurfaceLayoutProbes.PreviewKey(SearchBox, Key.F6);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"barFocus={f6 && ReferenceEquals(FocusManager.GetFocusedElement(this), BrandButton)}");
        SurfaceLayoutProbes.PreviewKey(BrandButton, Key.Tab);
        log.AppendLine($"barTab={ReferenceEquals(FocusManager.GetFocusedElement(this), PinToggle) && TagName.Text.Length > 5}");
        var enter = SurfaceLayoutProbes.PreviewKey(PinToggle, Key.Enter);
        var opens = 0;
        LibraryRequested += () => opens++;
        BrandButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        log.AppendLine($"barButton={!enter && opens == 1 && !string.IsNullOrEmpty(AutomationProperties.GetName(PinToggle))}");
        var back = SurfaceLayoutProbes.PreviewKey(PinToggle, Key.F6);
        log.AppendLine($"barBack={back && ReferenceEquals(FocusManager.GetFocusedElement(this), SearchBox) && original is not null
            && original == _selected?.Id && query == SearchBox.Text}");
    }

    internal async Task ProbeSurfaceExtras(StringBuilder log)
    {
        Backdrop.DegradeShell(Shell);
        SetTag("周五的发布验收工作组");
        ApplyFilter();
        await SurfaceLayoutProbes.Settle();
        SurfaceLayoutProbes.Note(log, Shell, TagFilter, ClearFilters);
        log.AppendLine($"longTag={TagName.Text.Length > 5 && AutomationProperties.GetName(TagFilter).Contains(TagName.Text)
            && SurfaceLayoutProbes.Inside(Shell, KindChips, FavoriteOnly, TagFilter, SubtypeButton, ClearFilters)}");
        SetKeyHints(true);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"caps={SurfaceLayoutProbes.Inside(Shell, FavoriteKeyBadge, TagKeyBadge, ClearFilters)}");
        SetKeyHints(false);
    }
}

public partial class SettingsWindow
{
    internal void ProbeRenderSample(string directory)
        => App.RenderToPng(_rows["look.content-size"], Path.Combine(directory, "content-sample.png"));

    internal void ProbeChooseSize(int index) => _segmented["look.content-size"][index].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    internal bool ProbeSample(int size, int line)
    {
        var samples = Descendants(_rows["look.content-size"]).OfType<TextBlock>().Where(t => t.IsVisible).ToArray();
        return samples.Any(t => AutomationProperties.GetAutomationId(t) == "ContentSample" && t.FontSize == size && t.LineHeight == line)
            && samples.Any(t => AutomationProperties.GetAutomationId(t) == "CompactSample" && t.FontSize == size - 2);
    }

    internal async Task ProbeSurfaceExtras(StringBuilder log)
    {
        using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            ProbeChooseSize(0);
        await SurfaceLayoutProbes.Settle();
        var sizes = _segmented["look.content-size"];
        log.AppendLine($"failedSize={sizes[4].IsChecked == true && sizes.Count(s => s.IsChecked == true) == 1
            && _store.Current.ContentFontSize == ContentFontSize.Larger && ProbeSample(22, 38)}");
        ProbeChooseSize(2);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"retrySize={sizes[2].IsChecked == true && ProbeSample(18, 31)
            && !Descendants(_rows["look.content-size"]).OfType<TextBlock>().Any(t => t.IsVisible && t.Text.Contains("没有生效"))}");
        JumpToItem("theme");
        ExpandNav();
        var card = _rows["theme"];
        _cards["theme"].ShowError("设置没能写入磁盘，这次修改没有生效。请检查磁盘空间和文件夹权限后再试一次。");
        await SurfaceLayoutProbes.Settle();
        var text = Descendants(card).OfType<TextBlock>().Single(t => t.Text == "主题");
        var words = (FrameworkElement)text.Parent;
        var editor = (FrameworkElement)_segmented["theme"][0].Parent;
        var error = Descendants(card).OfType<TextBlock>().Single(t => t.Text.StartsWith("设置没能"));
        log.AppendLine($"stacked={card.ActualWidth < 476 && SurfaceLayoutProbes.Bounds(words, card).Bottom <= SurfaceLayoutProbes.Bounds(editor, card).Top}");
        log.AppendLine($"errorFits={SurfaceLayoutProbes.Fits(error, card)}");
        _cards["theme"].ClearError();
        Width = 1000;
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"wide={SurfaceLayoutProbes.Bounds(words, card).Right <= SurfaceLayoutProbes.Bounds(editor, card).Left}");

        JumpToItem("record.images");
        await SurfaceLayoutProbes.Settle();
        var images = _toggles["record.images"];
        var saved = _store.Current;
        using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            images.IsChecked = !saved.RecordImages;
        log.AppendLine($"failedToggle={images.IsVisible && images.IsChecked == saved.RecordImages && ReferenceEquals(_store.Current, saved)}");
        JumpToItem("service.target-language");
        await SurfaceLayoutProbes.Settle();
        var language = _choices["service.target-language"];
        var old = language.SelectedItem;
        using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            language.SelectedIndex = language.SelectedIndex == 0 ? 1 : 0;
        log.AppendLine($"failedChoice={language.IsVisible && ReferenceEquals(old, language.SelectedItem) && ReferenceEquals(_store.Current, saved)}");
        var writes = 0;
        void Count(AppSettings _) => writes++;
        _store.Changed += Count;
        try
        {
            _store.Update(current => current with { ContentFontSize = ContentFontSize.Small, RecordFiles = !current.RecordFiles,
                TargetLanguage = "Japanese" }, AppPaths.SettingsFile);
            await SurfaceLayoutProbes.Settle();
            log.AppendLine($"follow={writes == 1 && sizes[1].IsChecked == true && _toggles["record.files"].IsChecked == !saved.RecordFiles
                && language.SelectedItem is ComboBoxItem { Content: "日语" }}");
        }
        finally { _store.Changed -= Count; }
    }
}

public partial class PanelWindow
{
    internal async Task ProbeSurfaceStart()
    {
        var run = TranslateAsync("Please confirm the meeting on Friday.");
        _foregroundTick?.Stop();
        await run;
    }

    internal async Task ProbeSurfaceExtras(StringBuilder log)
    {
        TemplateName.Text = "团队默认的长模板名称";
        ShowError(new TranslationUserError(TranslationErrorKind.Security, "连接失败", "请核对服务设置。", "fixture"));
        await SurfaceLayoutProbes.Settle();
        SurfaceLayoutProbes.Note(log, ContentScroll, RetryButton, ErrorSettingsButton, CopyErrorButton, ErrorDetailToggle);
        log.AppendLine($"panelLong={SurfaceLayoutProbes.Inside(Shell, TemplateButton, PinButton, CloseButton)}");
        log.AppendLine($"panelError={new[] { RetryButton, ErrorSettingsButton, CopyErrorButton, ErrorDetailToggle }.All(b => SurfaceLayoutProbes.Fits(b, ContentScroll, true))}");
        _userShellHeight = ActualHeight - ContentScroll.ActualHeight + 8;
        CapScrollToWorkArea(_monitor ?? throw new InvalidOperationException());
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"panelShort={ContentScroll.ViewportHeight >= 59 && ContentScroll.ScrollableHeight > 0
            && SurfaceLayoutProbes.Inside(Shell, CloseButton, CopyButton)}");
        CollapseError();
        OriginalText.Visibility = Visibility.Collapsed;
        WordHeader.Visibility = WordStarButton.Visibility = CardMeta.Visibility = Visibility.Visible;
        CardWord.Text = "internationalization";
        CardPhonetic.Text = "/ˌɪntərˌnæʃənələˈzeɪʃən/";
        CardMeta.Text = "四级 · 六级 · 考研";
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"word={SurfaceLayoutProbes.Inside(Shell, CardWord, CardPhonetic, WordSpeakButton, WordStarButton, CardMeta)}");
    }
}

internal partial class ReverseInputWindow
{
    internal async Task ProbeSurfaceStart()
    {
        OpenAt(new ScreenPoint(100, 100));
        InputBox.Text = "周五上午十点半。";
        for (var i = 0; i < 100 && _session.SettledOutput is null; i++) await Task.Delay(20);
        if (_session.SettledOutput is null) throw new TimeoutException();
    }

    internal async Task ProbeSurfaceExtras(StringBuilder log)
    {
        TemplateName.Text = "团队默认的长模板名称";
        await SurfaceLayoutProbes.Settle();
        SurfaceLayoutProbes.Note(log, Shell, TemplateChip, HintText, LookupButton, EnterButton);
        log.AppendLine($"reverseLong={SurfaceLayoutProbes.Inside(Shell, TemplateChip, LookupButton, EnterButton) && HintText.ActualWidth >= 42}");
        InputBox.Text = string.Concat(Enumerable.Repeat("请确认这段长文的显示和换行。\n", 16));
        for (var i = 0; i < 100 && _session.SettledOutput is null; i++) await Task.Delay(20);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"reverseTall={InputBox.LineCount > 5 && _session.SettledOutput is not null && SurfaceLayoutProbes.Inside(Shell, InputBox, OutputScroll, ResultActions, EnterButton)}");
        var before = _session.Direction;
        var entered = SurfaceLayoutProbes.PreviewKey(InputBox, Key.F6);
        await SurfaceLayoutProbes.Settle();
        var copy = ResultActions.Children.OfType<Button>().Single(b => Equals(b.Content, "复制"));
        var focused = ReferenceEquals(FocusManager.GetFocusedElement(this), copy);
        log.AppendLine($"commandFocus={entered && focused && copy.Focusable}");
        if (focused)
        {
            // Preview must leave Enter to the focused button, not post the draft.
            log.AppendLine($"commandEnter={!SurfaceLayoutProbes.PreviewKey(copy, Key.Enter) && !_session.WantCommit}");
            SurfaceLayoutProbes.PreviewKey(copy, Key.Tab);
            var edit = ResultActions.Children.OfType<Button>().Single(b => Equals(b.Content, "编辑 / 解释"));
            log.AppendLine($"commandTab={_session.Direction == before && ReferenceEquals(FocusManager.GetFocusedElement(this), edit)}");
            var returned = SurfaceLayoutProbes.PreviewKey(edit, Key.Escape);
            log.AppendLine($"commandBack={returned && IsVisible && ReferenceEquals(FocusManager.GetFocusedElement(this), InputBox)}");
        }
        // Hold a pending request without dispatching it. A late completion
        // after Escape must never produce a paste step, including while pinned.
        Pin();
        InputBox.Text = "pending request";
        var run = _session.Enter().Run!;
        var queued = _session.WantCommit;
        SurfaceLayoutProbes.PreviewKey(EnterButton, Key.Escape);
        var stopped = !_session.WantCommit && !_session.Running;
        var late = _session.Completed(run.Seq, "late");
        log.AppendLine($"pendingEscape={queued && stopped && IsVisible && !Pinned && late.Paste is null}");
    }
}

internal partial class PreviewWindow
{
    internal async Task ProbeSurfaceDraft(StringBuilder log)
    {
        EditHost.AppendText(" · 草稿");
        var commands = SurfaceLayoutProbes.PreviewKey(EditHost, Key.F6);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"previewFocus={commands && EditResultButton.Focusable && ReferenceEquals(FocusManager.GetFocusedElement(this), EditResultButton)}");
        if (commands) SurfaceLayoutProbes.PreviewKey(EditResultButton, Key.F6);
        EditHost.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount,
            Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"draft={HasEditedText && SurfaceLayoutProbes.Inside(Root, ResumeEdit, DraftState, EditResultButton, PinButton)}");
        ProbeClickPin();
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"keep={IsVisible && IsPinned && SurfaceLayoutProbes.Inside(Root, KeepDraft, DiscardDraft)}");
        log.AppendLine($"draftGuard={!ActionRow.IsEnabled && !HeaderRow.IsEnabled && ReferenceEquals(FocusManager.GetFocusedElement(this), KeepDraft)}");
        var cancelled = SurfaceLayoutProbes.PreviewKey(KeepDraft, Key.Escape);
        await SurfaceLayoutProbes.Settle();
        log.AppendLine($"draftEscape={cancelled && EditHost.IsVisible && IsPinned && HasEditedText && !DiscardChoice.IsVisible
            && EditHost.Text.EndsWith(" · 草稿") && ActionRow.IsEnabled && HeaderRow.IsEnabled}");
    }
}
#endif
