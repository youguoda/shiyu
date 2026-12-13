#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>设置窗的调试探针区（只在 Debug 构建存在，同 App.DebugProbes.cs）。</summary>
public partial class SettingsWindow
{
    /// <summary>设置窗此刻停在哪一页（探针 bar-pin：窄条头部的齿轮该落到「窄条」页）。</summary>
    internal static string ProbeCurrentPage => _lastPage;

    // PrintWindow can return only the native title bar. Measure the actual
    // selected WPF control, not an accent-coloured patch elsewhere in the frame.
    internal async void ProbeTheme(string directory)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!IsVisible || !_rows.TryGetValue("theme", out var row)) return;
        var chips = Descendants(row).OfType<System.Windows.Controls.Primitives.ToggleButton>()
            .Where(button => button.IsVisible && button.IsChecked == true).ToArray();
        if (chips.Length != 1 || Content is not FrameworkElement root) return;
        App.RenderToPng(root, Path.Combine(directory, "settings-theme.png"));
        App.RenderToPng(chips[0], Path.Combine(directory, "settings-theme-chip.png"));
    }

    /// <summary>
    /// 探针命令 credentials（用户需求 2026-10-10：记得保存凭据、可以显示、配过哪些服务商、方便切换）。
    /// 设置里已经存着 DeepSeek 与智谱两家、当前在智谱上。依次看：凭据卡打码、点「显示」看全、再收起；
    /// 预设下拉的「✓ 已保存」；已保存列表与「当前使用」；在列表里切到 DeepSeek 后表单、下拉、凭据卡
    /// 都跟过来；在下拉里挑一家没存过的，凭据卡变回输入框、提示说这家还没有。日志里不出现任何密钥。
    /// </summary>
    internal async Task<string> ProbeCredentials(string picture)
    {
        var log = new StringBuilder();

        async Task Settle()
        {
            for (var round = 0; round < 4; round++)
            {
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        string Card()
        {
            var editor = _credential!;
            var root = (StackPanel)editor.Element;
            var saved = (StackPanel)root.Children[0];
            var entry = (StackPanel)root.Children[1];
            var shown = (TextBlock)saved.Children[0];
            var reveal = (Button)saved.Children[1];
            var masked = !shown.Text.Contains("probe", StringComparison.Ordinal);
            return FormattableString.Invariant(
                $"saved={saved.Visibility == Visibility.Visible}|entry={entry.Visibility == Visibility.Visible}|masked={masked}|length={shown.Text.Length}|reveal={ButtonWord(reveal)}");
        }

        string Picker()
        {
            var picker = Descendants(this).OfType<ComboBox>()
                .First(box => box.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "deepseek")));
            var marked = picker.Items.OfType<ComboBoxItem>()
                .Where(item => item.Content is string text && text.EndsWith("✓ 已保存", StringComparison.Ordinal))
                .Select(item => item.Tag)
                .ToList();
            return FormattableString.Invariant(
                $"selected={(picker.SelectedItem as ComboBoxItem)?.Tag}|marked={string.Join("+", marked)}");
        }

        string List()
        {
            var lines = _savedProviders!.Element.Children.OfType<Grid>().ToList();
            var current = lines.Select((line, index) => (line, index))
                .Where(pair => System.Windows.Automation.AutomationProperties.GetName(pair.line).EndsWith("当前使用", StringComparison.Ordinal))
                .Select(pair => pair.index)
                .ToList();
            return FormattableString.Invariant($"lines={lines.Count}|current={string.Join("+", current)}");
        }

        await Settle();
        log.AppendLine("card|" + Card());
        log.AppendLine("picker|" + Picker());
        log.AppendLine("list|" + List());

        // 显示 → 看全；再点 → 收起。
        var savedRow = (StackPanel)((StackPanel)_credential!.Element).Children[0];
        var reveal = (Button)savedRow.Children[1];
        reveal.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Settle();
        var shownFull = ((TextBlock)savedRow.Children[0]).Text == _store.Current.KeyFor(_store.Current.BackendBaseUrl);
        log.AppendLine(FormattableString.Invariant($"revealed|full={shownFull}|reveal={ButtonWord(reveal)}"));
        reveal.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Settle();
        log.AppendLine("hidden|" + Card());

        // 在列表里切到 DeepSeek。
        var deepSeek = _store.Current.SavedProviders.First(provider => provider.PresetId == "deepseek");
        SwitchToProvider(deepSeek);
        await Settle();
        var url = _textBoxes["service.base-url"].Text;
        var model = _textBoxes["service.model"].Text;
        log.AppendLine(FormattableString.Invariant(
            $"switched|url={url}|model={model}|configured={_store.Current.Backend.IsConfigured}"));
        log.AppendLine("switchedCard|" + Card());
        log.AppendLine("switchedPicker|" + Picker());
        log.AppendLine("switchedList|" + List());

        // 在下拉里挑一家没存过的（百炼）：凭据卡变回输入框，提示说这家还没有。
        var picker = Descendants(this).OfType<ComboBox>()
            .First(box => box.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, "deepseek")));
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, "bailian"));
        await Settle();
        var hint = _presetRow!.KeyHint;
        log.AppendLine(FormattableString.Invariant(
            $"fresh|configured={_store.Current.Backend.IsConfigured}|hint={hint.Visibility == Visibility.Visible}"));
        log.AppendLine("freshCard|" + Card());

        // 切回 DeepSeek，渲一张看得见两家都在的图。
        picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, "deepseek"));
        await Settle();
        JumpToItem("service.api-key");
        await Settle();
        if (Content is FrameworkElement root)
        {
            App.RenderToPng(root, picture);
        }

        return log.ToString();
    }

    /// <summary>
    /// 探针命令 settings-more（评审 2026-10-16 F-15）：「快速粘贴」页首屏有常驻钉住、没有文本行数（折在「更多」里），
    /// 深链到文本行数时那一折自己打开、它露出来。前后各渲一张图。判断在这里做完，日志只有真假。
    /// </summary>
    internal async Task<string> ProbeMore(string closedPicture, string openPicture)
    {
        async Task Settle()
        {
            for (var round = 0; round < 4; round++)
            {
                await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
        }

        SelectPage("bar");
        await Settle();
        var common = _rows["bar.pinned"].IsVisible;
        var folded = !_rows["bar.text-lines"].IsVisible;
        if (Content is FrameworkElement closedRoot)
        {
            App.RenderToPng(closedRoot, closedPicture);
        }

        JumpToItem("bar.text-lines");
        await Settle();
        var unfolded = _rows["bar.text-lines"].IsVisible;
        if (Content is FrameworkElement openRoot)
        {
            App.RenderToPng(openRoot, openPicture);
        }

        var log = new StringBuilder();
        log.AppendLine($"more|common={common}|folded={folded}|unfolded={unfolded}");
        try
        {
            var settings = File.ReadAllBytes(AppPaths.SettingsFile);
            var previous = _store.Current;
            void Press(Key key) => _searchBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(this)!, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Width = 660;
            Height = 480;
            await Settle();
            var openSearch = Descendants(NavPane).OfType<Button>()
                .Single(b => b.IsVisible && AutomationProperties.GetName(b) == "搜索设置");
            // The button is collapsed once the full input is shown. Measure
            // it before invoking it, and the replacement input afterwards.
            var canOpen = openSearch.IsEnabled && openSearch.ActualWidth > 0 && openSearch.ActualHeight > 0
                && openSearch.InputHitTest(new Point(openSearch.ActualWidth / 2, openSearch.ActualHeight / 2)) is not null;
            openSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            var compact = canOpen && !openSearch.IsVisible && _searchBox.IsVisible && _searchBox.ActualWidth > 100;
            _searchBox.Text = "翻译";
            await Settle();
            Width = 648;
            await Settle();
            var resized = _searchBox.IsVisible && ResultsHost.IsVisible;
            void Compose(RoutedEvent kind) => _searchBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, _searchBox, "test")) { RoutedEvent = kind });
            Compose(TextCompositionManager.PreviewTextInputStartEvent);
            Press(Key.Enter);
            Press(Key.Escape);
            var ime = ResultsHost.IsVisible && _searchBox.Text == "翻译" && _lastPage == "bar";
            Compose(TextCompositionManager.PreviewTextInputEvent);
            for (var i = 1; i < _resultRows.Count; i++) Press(Key.Down);
            await Settle();
            var last = _resultRows.Last();
            var top = last.TranslatePoint(default, ResultsHost).Y;
            var visible = _searchCursor == _resultRows.Count - 1 && _resultRows.Count >= 8
                && top >= 0 && top + last.ActualHeight <= ResultsHost.ActualHeight;
            var named = _resultRows.All(row => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(row)));
            Press(Key.Escape);
            await Settle();
            var escape = _searchBox.Text.Length == 0 && !ResultsHost.IsVisible && !_searchBox.IsVisible && openSearch.IsVisible;
            openSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            _searchBox.Text = "missing-setting";
            Press(Key.Enter);
            var none = ResultsHost.IsVisible && _resultRows.Count == 0 && _lastPage == "bar";
            _searchBox.Text = "关闭提示音";
            await Settle();
            var exact = _searchHits.FirstOrDefault()?.Item.Id == "action.sound";
            Press(Key.Enter);
            await Settle();
            var sound = _rows["action.sound"];
            var y = sound.TranslatePoint(default, PageScroller).Y;
            var opened = sound.IsVisible && !ResultsHost.IsVisible && y >= -1 && y < PageScroller.ActualHeight;
            openSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            _searchBox.Text = "贴边隐藏";
            await Settle();
            var parent = !_store.Current.BarPinned && AutomationProperties.GetName(_resultRows.First()).Contains("常驻钉住");
            Press(Key.Enter);
            await Settle();
            parent = parent && _rows["bar.pinned"].IsVisible && !_rows["bar.edge-dock"].IsVisible;
            var quiet = ReferenceEquals(previous, _store.Current) && settings.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile));
            log.AppendLine($"search|compact={compact}|resized={resized}|ime={ime}|visible={visible}|named={named}|escape={escape}|none={none}|exact={exact}|opened={opened}|parent={parent}|quiet={quiet}");
        }
        catch (Exception failure)
        {
            // expected: keep unrelated checks running, without writing settings or query text.
            log.AppendLine($"search|error={failure.GetType().Name}");
        }
        try
        {
            JumpToItem("exclusions");
            await Settle();
            var row = _rows["exclusions"];
            T Control<T>(string id) where T : FrameworkElement => Descendants(row).OfType<T>()
                .Single(c => AutomationProperties.GetAutomationId(c) == id);
            var toggle = Control<ToggleButton>("ExclusionTrial");
            toggle.IsChecked = true;
            await Settle();
            var app = Control<TextBox>("TrialApp");
            var sample = Control<TextBox>("TrialText");
            var result = Control<TextBlock>("TrialResult");
            var run = Control<Button>("TrialCheck");
            var clear = Control<Button>("TrialClear");
            var named = new FrameworkElement[] { app, sample, run, clear }
                .All(c => c.IsVisible && !string.IsNullOrEmpty(AutomationProperties.GetName(c)));
            // Render before entering any sample. Diagnostics must never persist trial text.
            App.RenderToPng(row, Path.Combine(DebugOverrides.ProbeDirectory!, "exclusions-empty.png"));
            var settings = File.ReadAllBytes(AppPaths.SettingsFile);
            var entries = Shell!.Store.Count();
            var previous = _store.Current;
            async Task<bool> Check(string expected)
            {
                run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                for (var i = 0; i < 100 && !run.IsEnabled; i++) await Task.Delay(20);
                return result.Text.Contains(expected) && !result.Text.Contains("sample-value");
            }

            app.Text = "KeePassXC";
            sample.Text = "sample-value";
            var preset = await Check("内置");
            app.Text = "editor";
            var reset = result.Text.Length == 0;
            var ordinary = await Check("未命中");
            sample.Text = "fixture-sample-value";
            var pattern = await Check("第 1 条");
            clear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var cleared = app.Text.Length == 0 && sample.Text.Length == 0 && result.Text.Length == 0
                && !app.CanUndo && !sample.CanUndo;
            sample.Text = "fixture-sample-value";
            run.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            toggle.IsChecked = false;
            await Settle();
            var foldedEmpty = sample.Text.Length == 0 && result.Text.Length == 0;
            toggle.IsChecked = true;
            app.Text = "sample-value";
            SelectPage("general");
            await Settle();
            var quiet = ReferenceEquals(previous, _store.Current) && Shell.Store.Count() == entries
                && File.ReadAllBytes(AppPaths.SettingsFile).SequenceEqual(settings);
            log.AppendLine($"trial|named={named}|preset={preset}|reset={reset}|ordinary={ordinary}|pattern={pattern}|cleared={cleared}|folded={foldedEmpty}|left={app.Text.Length == 0}|quiet={quiet}");
        }
        catch (Exception failure)
        {
            // expected: preserve the other checks without exposing sample text or settings.
            log.AppendLine($"trial|error={failure.GetType().Name}");
        }
        try { await ProbeSettingsFollow(log); }
        catch (Exception failure)
        {
            // expected: diagnostics never include rule values or user-facing exception text.
            log.AppendLine($"follow|error={failure.GetType().Name}");
        }
        return log.ToString();
    }

    /// <summary>「显示 / 收起」钮此刻的字，写成 ASCII 给探针脚本（脚本只认 ASCII）。</summary>
    private static string ButtonWord(Button reveal) => Equals(reveal.Content, "显示") ? "show" : "hide";

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child))
            {
                yield return deeper;
            }
        }
    }
}
#endif
