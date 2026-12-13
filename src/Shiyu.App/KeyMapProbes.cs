#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class SettingsWindow
{
    private sealed class KeyLease : IDisposable { public void Dispose() { } }

    // Test the actual menu factory and rendered controls, never RegisterHotKey,
    // the shell's live settings, native menu commands or the system clipboard.
    internal static async void ProbeKeyMap(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || !DebugOverrides.FakeBackend
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        void Check(string name, bool ok) => log.AppendLine($"{name}={ok}");
        var actions = Enum.GetValues<HotkeyAction>().ToDictionary(a => a, _ => new Action(() => throw new InvalidOperationException()));
        var menu = new Dictionary<string, HotkeyAction>
        {
            ["quick-paste"] = HotkeyAction.QuickBar, ["translate-clipboard"] = HotkeyAction.ClipboardTranslate,
            ["reverse-input"] = HotkeyAction.ReverseInput, ["library"] = HotkeyAction.Library,
        };
        var slots = new Dictionary<string, HotkeyAction>
        {
            ["hotkey.capture"] = HotkeyAction.CaptureSelection, ["hotkey.quickbar"] = HotkeyAction.QuickBar,
            ["hotkey.clipboard"] = HotkeyAction.ClipboardTranslate, ["hotkey.library"] = HotkeyAction.Library,
            ["hotkey.reverse"] = HotkeyAction.ReverseInput,
        };
        bool Matches(SettingsStore store, bool paused = false)
        {
            var rows = TrayModule.MenuRows(store, paused);
            var expected = HotkeyPlan.Build(store.Current).Bindings
                .Where(b => store.HotkeyStatusFor(b.Action) == HotkeyStatus.Active)
                .ToDictionary(b => b.Action, b => b.Spec.ToString());
            return menu.All(item => rows.Count(r => r.Key == item.Key && r.Label == KeyMap.TrayLabel(item.Value)
                && r.Accelerator == expected.GetValueOrDefault(item.Value)) == 1)
                && rows.All(r => r.Accelerator is null || menu.ContainsKey(r.Key))
                && rows.Count(r => r.Key == "keymap" && r.Label == "键位速查…") == 1
                && rows.Any(r => r.Key == "resume") == paused;
        }

        SettingsWindow? window = null;
        var stage = "menu";
        try
        {
            var defaults = new SettingsStore(new AppSettings());
            Check("unverified", Matches(defaults));
            defaults.AttachHotkeys((_, _) => new KeyLease(), actions);
            Check("defaults", Matches(defaults) && Matches(defaults, paused: true));
            var path = Path.Combine(directory, "keymap-fixture.json");
            var store = new SettingsStore(new AppSettings
            {
                QuickBarHotkey = "Ctrl+J", LibraryHotkey = "Ctrl+K", ClipboardTranslateHotkey = "",
            });
            store.AttachHotkeys((b, _) => b.Spec.Key == 'J' ? null : new KeyLease(), actions);
            Check("busy", Matches(store) && store.HotkeyStatusFor(HotkeyAction.QuickBar) == HotkeyStatus.Unavailable);
            stage = "settings";
            window = new SettingsWindow(store) { ShowActivated = false, Width = 640, Height = 480 };
            window.Show();
            window.JumpToItem("hotkeys.cheatsheet");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool EditorsMatch() => slots.All(pair =>
            {
                var state = store.HotkeyStatusFor(pair.Value);
                var label = state switch
                {
                    HotkeyStatus.Active => "已注册", HotkeyStatus.Unavailable => "未能注册",
                    HotkeyStatus.Unset => "未设置", _ => "未验证",
                };
                return window._textBoxes[pair.Key].Text == (KeyMap.Combination(pair.Value, store.Current) ?? "")
                    && window._hotkeyStatus[pair.Key].Text.StartsWith(label, StringComparison.Ordinal);
            });
            Check("editors", EditorsMatch());
            store.Update(s => s with { QuickBarHotkey = "Ctrl+K", LibraryHotkey = "Ctrl+L", ReverseInputHotkey = "" }, path);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("changed", Matches(store) && EditorsMatch());
            var refused = false;
            try { store.Update(s => s with { LibraryHotkey = "Ctrl+J" }, path); }
            catch (SettingsSaveException) { refused = true; }
            Check("rollback", refused && store.Current.LibraryHotkey == "Ctrl+L" && Matches(store) && EditorsMatch());
            var alias = new SettingsStore(new AppSettings { LibraryHotkey = "shift + control + l" });
            alias.AttachHotkeys((_, _) => new KeyLease(), actions);
            Check("canonical", Matches(alias));

            stage = "reference";
            var card = window._rows["hotkeys.cheatsheet"];
            var tabs = Descendants(card).OfType<RadioButton>().Where(b => b.Tag is KeySurface).ToArray();
            window.JumpToItem("hotkeys.cheatsheet");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("start", tabs.Length > 0 && tabs.All(button =>
                button.TranslatePoint(default, window.PageScroller).Y >= -1
                && button.TranslatePoint(new Point(0, button.ActualHeight), window.PageScroller).Y <= window.PageScroller.ActualHeight + 1));
            Check("surfaces", tabs.Length == Enum.GetValues<KeySurface>().Length
                && tabs.Select(b => b.Tag).Distinct().Count() == tabs.Length);
            foreach (var width in new[] { 640, 880 })
            {
                window.Width = width;
                var complete = true;
                var fits = true;
                foreach (var surface in Enum.GetValues<KeySurface>())
                {
                    var tab = tabs.SingleOrDefault(b => Equals(b.Tag, surface));
                    if (tab is null) { complete = fits = false; break; }
                    tab.IsChecked = true;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var rows = Descendants(card).OfType<Grid>().Where(g => g.Tag is KeyMapRow).ToArray();
                    var expected = KeyMap.ForSurface(surface);
                    complete &= tab.IsVisible && rows.Length == expected.Count && rows.Length > 0
                        && rows.Select(r => r.Tag).SequenceEqual(expected)
                        && tabs.Count(b => b.IsChecked == true) == 1;
                    foreach (var row in rows)
                    {
                        var entry = (KeyMapRow)row.Tag;
                        var key = KeyMap.EffectiveKey(entry, surface);
                        var caps = Descendants(row).OfType<ContentControl>().Where(c => c.IsVisible)
                            .Select(c => c.Content?.ToString()).ToArray();
                        complete &= expected.Contains(entry) && key is not null
                            && AutomationProperties.GetName(row).Contains(key)
                            && Descendants(row).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == entry.Name)
                            && caps.SequenceEqual(key.Split(" / ").SelectMany(KeyMap.Chips));
                    }
                    fits &= Descendants(card).OfType<FrameworkElement>()
                        .Where(v => v.IsVisible && v is TextBlock or ContentControl)
                        .All(v => v.ActualWidth > 0 && v.ActualHeight > 0 && v.TranslatePoint(default, card).X >= -1
                            && v.TranslatePoint(new Point(v.ActualWidth, 0), card).X <= card.ActualWidth + 1);
                }
                Check($"keys{width}", complete);
                Check($"fit{width}", fits);
            }
            stage = "history";
            await LibraryWindow.ProbeShortcutSheets(shell, Check);
            stage = "enter";
            await BarWindow.ProbeEnterKeys(shell, Check);
            await ReverseInputWindow.ProbeEnterKeys(shell, Check);
        }
        catch (Exception failure)
        {
            // expected: log only the test stage and type, not the user's key combinations.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            window?.Close();
            File.WriteAllText(Path.Combine(directory, "shortcuts.log"), log.AppendLine("done").ToString());
        }
    }
}

internal partial class BarWindow
{
    internal static async Task ProbeEnterKeys(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var item = shell.Store.Append("formatted", "fixture", DateTimeOffset.UtcNow, "<b>formatted</b>", "rtf");
        var bar = new BarWindow(shell.Store, shell.Icons, io, new SelectionCapture(io),
            shell.Settings with { BarPinned = true, PreviewOnHover = false }, shell.FileIcons, shell.FileProbe)
            { ShowActivated = false, IsHitTestVisible = false, Topmost = false };
        try
        {
            bar.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var text = bar.VisibleRows.Single(row => row.Id == item.Id);
            bar.Select(text);
            check("contextKeys", new[] { "paste", "plain", "copy", "open", "pin", "favorite", "note", "group", "delete" }
                .All(action => ShortcutFor(action) == KeyMap.EffectiveKey(KeyMap.Find(action)!, KeySurface.Bar)));
            var groupRow = (Button)bar.GroupSubmenuItem(text);
            check("groupKey", ((DockPanel)groupRow.Content).Children.OfType<TextBlock>().Any(t =>
                t.Text.Contains(KeyMap.HintKey("group", KeySurface.Bar)!) && t.Text.Contains('▸')));
            foreach (var modifier in new[] { ModifierKeys.Shift, ModifierKeys.Alt, ModifierKeys.Windows,
                ModifierKeys.Control | ModifierKeys.Shift, ModifierKeys.Control | ModifierKeys.Alt })
                bar.PasteFromEnter(modifier, false);
            bar.PasteFromEnter(ModifierKeys.None, true);
            check("modified", io.Writes == 0 && shell.Store.Get(item.Id)!.UseCount == 0);

            var before = io.Writes;
            var image = bar.VisibleRows.First(row => row.Kind == EntryKind.Image);
            var uses = shell.Store.Get(image.Id)!.UseCount;
            bar.Select(image);
            bar.PasteFromEnter(ModifierKeys.Control, false);
            check("image", io.Writes == before && shell.Store.Get(image.Id)!.UseCount == uses && bar.IsVisible);
            var files = bar.VisibleRows.First(row => row.Kind == EntryKind.Files);
            uses = shell.Store.Get(files.Id)!.UseCount;
            bar.Select(files);
            bar.PasteFromEnter(ModifierKeys.Control, false);
            check("files", io.Writes == before && shell.Store.Get(files.Id)!.UseCount == uses && bar.IsVisible
                && bar.FeedbackLabel.Text.Contains("文字条目"));
            bar.Select(text);
            before = io.Writes;
            bar.PasteFromEnter(ModifierKeys.Control, false);
            check("plain", io.Writes == before + 1 && io.Value == item.Text);
            bar.PasteFromEnter(ModifierKeys.None, false);
            check("rich", io.Writes == before + 2 && io.Value == "rich:formatted:<b>formatted</b>:rtf" && io.Pastes == 0);
        }
        finally { bar.Close(); }
    }
}

internal partial class ReverseInputWindow
{
    internal static async Task ProbeEnterKeys(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var calls = 0;
        var window = new ReverseInputWindow(shell.Settings, () =>
        {
            calls++;
            return new DebugFakeBackend();
        }, new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { })
            { ShowActivated = false, IsHitTestVisible = false };
        try
        {
            window.OpenAt(new ScreenPoint(120, 120));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.InputBox.Text = "fixture";
            var line = !window.HandleEnter(ModifierKeys.Shift, false);
            window.HandleEnter(ModifierKeys.Control, false);
            window.HandleEnter(ModifierKeys.Alt, false);
            window.HandleEnter(ModifierKeys.Windows, false);
            window.HandleEnter(ModifierKeys.None, true);
            check("reverse", line && calls == 0 && !window._session.WantCommit && io.Writes == 0 && io.Pastes == 0);
            bool ButtonOwns(ModifierKeys modifiers, bool handled)
            {
                var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                    Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = window.EnterButton };
                return window.RouteCommandKey(key, modifiers) && key.Handled == handled;
            }
            check("reverseButton", ButtonOwns(ModifierKeys.Control, true) && ButtonOwns(ModifierKeys.Shift, true)
                && ButtonOwns(ModifierKeys.None, false) && calls == 0);
            check("intent", window.HandleEnter(ModifierKeys.None, false) && calls == 1 && window._session.WantCommit);
        }
        finally { window.CloseForGood(); }
    }
}

public partial class LibraryWindow
{
    internal static async Task ProbeShortcutSheets(AppShell shell, Action<string, bool> check)
    {
        using var store = EntryStore.Open(":memory:");
        var io = new PasteFixture();
        var history = store.Append("history", "fixture", DateTimeOffset.UtcNow);
        var library = new LibraryWindow(store, io, shell.Images, _ => throw new NotSupportedException(), shell.Icons)
            { ShowActivated = false, IsHitTestVisible = false, Width = 720, Height = 480 };
        store.LogTranslation("original", "translation", TranslationOrigin.Panel, "fixture", DateTimeOffset.UtcNow);
        try
        {
            library.Show();
            foreach (var surface in new[] { KeySurface.Library, KeySurface.TranslationLog })
            {
                if (surface == KeySurface.TranslationLog) library.ShowTranslationLogPage();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var sheet = library.CreateCheatSheet();
                sheet.ShowActivated = false;
                sheet.IsHitTestVisible = false;
                sheet.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var viewer = (ScrollViewer)sheet.Content;
                var host = (StackPanel)viewer.Content;
                var tab = ((WrapPanel)host.Children[0]).Children.OfType<RadioButton>().Single(b => b.IsChecked == true);
                var entries = (StackPanel)((ContentControl)host.Children[1]).Content;
                var rows = entries.Children.OfType<Grid>().Select(grid => (KeyMapRow)grid.Tag).ToArray();
                var fits = sheet.ActualHeight <= library.ActualHeight && viewer.ScrollableWidth == 0
                    && (surface != KeySurface.Library || viewer.ScrollableHeight > 0);
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(sheet)!,
                    Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                sheet.RaiseEvent(escape);
                check(surface == KeySurface.Library ? "history" : "log", Equals(tab.Tag, surface)
                    && rows.SequenceEqual(KeyMap.ForSurface(surface)) && fits && escape.Handled && !sheet.IsVisible);
                if (sheet.IsVisible) sheet.Close();

                var isHistory = surface == KeySurface.Library;
                var list = isHistory ? library.EntryList : library.LogList;
                list.SelectedIndex = 0;
                var before = io.Writes;
                void Enter(ModifierKeys modifiers)
                {
                    var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(library)!,
                        Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = list };
                    library.HandleLibraryKey(key, modifiers);
                }
                Enter(ModifierKeys.Shift);
                Enter(ModifierKeys.Alt);
                Enter(ModifierKeys.Control);
                check(isHistory ? "historyModified" : "logModified", io.Writes == before
                    && (!isHistory || store.Get(history.Id)!.UseCount == 0));
                before = io.Writes;
                Enter(ModifierKeys.None);
                check(isHistory ? "historyCopy" : "logCopy", io.Writes == before + 1
                    && io.Value == (isHistory ? "history" : "translation"));
            }
            library.LogList.SelectedIndex = 0;
            var writes = io.Writes;
            var original = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(library)!,
                Environment.TickCount, Key.O) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            library.LogList.RaiseEvent(original);
            check("original", original.Handled && io.Value == "original" && io.Writes == writes + 1 && io.Pastes == 0);
        }
        finally { library.Close(); }
    }
}
#endif
