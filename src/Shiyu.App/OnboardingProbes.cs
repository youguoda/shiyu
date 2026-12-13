#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

internal sealed partial class OnboardingWindow
{
    private sealed class PracticeRegistration : IDisposable
    {
        public void Dispose() { }
    }

    private static IEnumerable<FrameworkElement> Visible(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is not FrameworkElement { IsVisible: true } child) continue;
            yield return child;
            foreach (var item in Visible(child)) yield return item;
        }
    }

    private static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    private static async Task Click(Button button)
    {
        if (!button.IsVisible || !button.IsEnabled || button.ActualWidth <= 0) throw new InvalidOperationException();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
    }

    private static bool Press(UIElement input, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        input.RaiseEvent(args);
        return args.Handled;
    }

    internal static async void ProbePractice(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || !DebugOverrides.FakeBackend
            || DebugOverrides.ProbeDirectory is not { } directory
            || !Path.GetFullPath(AppPaths.SettingsFile).Equals(Path.GetFullPath(Path.Combine(directory, "settings.json")),
                StringComparison.OrdinalIgnoreCase)) return;
        var log = new StringBuilder();
        void Check(string name, bool pass) => log.AppendLine($"{name}={pass}");
        var before = shell.Store.Count();
        var translations = shell.Store.CountTranslationLog();
        var initial = new AppSettings { TargetLanguage = "French", QuickBarHotkey = "Ctrl+J", RecordImages = false };
        var store = new SettingsStore(initial);
        var changes = 0;
        store.Changed += _ => changes++;
        store.AttachHotkeys((binding, _) => binding.Spec == HotkeySpec.Parse("Ctrl+J") ? null : new PracticeRegistration(),
            Enum.GetValues<HotkeyAction>().ToDictionary(a => a, _ => new Action(() => { })));
        var stage = "open";
        OnboardingWindow? window = null;
        SettingsWindow? settings = null;
        try
        {
            initial.Save(AppPaths.SettingsFile);
            var bytes = File.ReadAllBytes(AppPaths.SettingsFile);
            window = new OnboardingWindow(store, true, shell) { ShowActivated = false };
            window.Show();
            await Settle();
            var view = window._practice;
            var query = view.Query;
            Check("start", query.IsVisible && view.Results.Items.Count == 3 && view.Service.IsVisible
                && AutomationProperties.GetName(query).Contains("会议") && window._next.IsVisible);
            Check("busy", view.Shortcut.Text.Contains("未能注册") && view.Shortcut.Text.Contains("托盘"));
            Check("fit", window._body.ScrollableHeight < 1 && view.Receiver.ActualWidth > 0 && view.Shortcut.ActualHeight > 0);
            stage = "keys";
            Check("wrong", Press(query, Key.Enter) && view.Feedback.Text.Contains("不是") && window.IsVisible);
            Check("arrow", Press(query, Key.Down) && Press(query, Key.Enter) && view.Receiver.Text == "周五会议号：8652");
            query.Text = "no match";
            Check("empty", Press(query, Key.Enter) && view.NoMatches.IsVisible && !view.Receiver.Text.Contains("8652"));
            Check("escape", Press(query, Key.Escape) && window.IsVisible && query.Text.Length == 0);
            query.Text = "8652";
            void Compose(RoutedEvent kind) => query.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, query, "test")) { RoutedEvent = kind });
            Compose(TextCompositionManager.PreviewTextInputStartEvent);
            Press(query, Key.Enter);
            Press(query, Key.Escape);
            Check("ime", view.Composing && query.Text == "8652" && !view.Receiver.Text.Contains("8652") && window.IsVisible);
            Compose(TextCompositionManager.PreviewTextInputEvent);
            query.SelectAll();
            Check("clipboard", !ApplicationCommands.Copy.CanExecute(null, query)
                && !ApplicationCommands.Cut.CanExecute(null, query) && !ApplicationCommands.Paste.CanExecute(null, query));
            Check("number", view.Results.Items.Count == 1 && Press(query, Key.Enter) && view.Feedback.Text.Contains("成功"));
            query.Text = "会议";
            await Settle();
            var row = (ListBoxItem)view.Results.ItemContainerGenerator.ContainerFromIndex(0);
            void SendMouse(RoutedEvent kind) => row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = kind });
            SendMouse(Mouse.PreviewMouseDownEvent);
            SendMouse(Mouse.PreviewMouseUpEvent);
            Check("click", view.Receiver.Text == "周五会议号：8652" && view.Feedback.Text.Contains("成功"));
            stage = "demo";
            await Click(window._example);
            Check("disclose", window._destination.IsVisible && window._destination.Text.Contains("未配置")
                && !Visible(window).OfType<PasswordBox>().Any());
            await Click(Visible(window).OfType<Button>().Single(b => Equals(b.Content, "查看示例译文")));
            Check("reveal", Visible(window).OfType<TextBlock>().Any(t => t.Text == "请在周五之前确认会议时间。"));
            await Click(window._back);
            Check("return", query.Text == "会议" && view.Receiver.Text == "周五会议号：8652");
            await Click(window._example);
            await Click(window._back);
            stage = "cancel";
            await Click(view.Privacy);
            window._recordImages!.IsChecked = true;
            await Click(window._back);
            await Click(view.Service);
            Check("preselect", window._backendChoice == TranslationBackendKind.Free && window._languageState!.Text == "French");
            await Click(window._back);
            await Click(view.Hotkeys);
            var plate = Visible(window).OfType<Border>().Single(b => AutomationProperties.GetName(b).StartsWith("快速粘贴快捷键"));
            Check("keyEscape", Press(plate, Key.Enter) && window._quickRecorder!.IsListening && Press(plate, Key.Escape)
                && !window._quickRecorder.IsListening && window._page == Page.Hotkeys);
            window._quickRecorder!.SetValue("Ctrl+K");
            await Click(window._back);
            Check("untouched", changes == 0 && ReferenceEquals(initial, store.Current)
                && bytes.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)));
            stage = "privacy";
            await Click(view.Privacy);
            window._recordFiles!.IsChecked = false;
            store.Update(s => s with { RecordImages = true }, AppPaths.SettingsFile);
            using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Click(window._next);
            Check("failed", window._saveError.IsVisible && window._page == Page.Privacy && store.Current.RecordFiles);
            await Click(window._next);
            Check("retry", window._page == Page.Practice && !store.Current.RecordFiles && store.Current.RecordImages);
            stage = "service";
            await Click(view.Service);
            store.Update(s => s with { TargetLanguage = "German" }, AppPaths.SettingsFile);
            await Click(window._next);
            Check("stale", window._saveError.IsVisible && store.Current.TargetLanguage == "German"
                && store.Current.TranslationBackend == TranslationBackendKind.OwnKey);
            await Click(window._back);
            await Click(view.Service);
            await Click(window._next);
            Check("save", store.Current.TranslationBackend == TranslationBackendKind.Free && store.Current.TargetLanguage == "German");
            await Click(window._example);
            Check("free", window._destination.Text.Contains("微软") && window._destination.Text.Contains("腾讯"));
            await Click(window._back);
            stage = "hotkey";
            await Click(view.Hotkeys);
            window._quickRecorder!.SetValue("Ctrl+K");
            await Click(window._next);
            Check("active", view.Shortcut.Text.Contains("Ctrl+K") && !view.Shortcut.Text.Contains("未能注册"));
            await Click(view.Hotkeys);
            window._quickRecorder!.SetValue("Ctrl+J");
            await Click(window._next);
            Check("collision", window._saveError.IsVisible && window._quickRecorder.Value == "Ctrl+K"
                && store.Current.QuickBarHotkey == "Ctrl+K");
            await Click(window._back);
            window.Width = 420;
            await Settle();
            Check("narrow", view.Service.TranslatePoint(new Point(view.Service.ActualWidth, 0), window).X <= window.ActualWidth
                && view.Receiver.ActualWidth > 120 && window._next.ActualWidth > 0);
            window.MaxHeight = 360;
            await Click(view.Service);
            Press(window._ownCard!, Key.Space);
            await Settle();
            var corner = window._next.TranslatePoint(new Point(window._next.ActualWidth, window._next.ActualHeight), window);
            Check("short", window._body.ScrollableHeight > 0 && corner.X <= window.ActualWidth && corner.Y <= window.ActualHeight
                && window._next.ActualWidth >= window._next.DesiredSize.Width - window._next.Margin.Left - window._next.Margin.Right);
            Press(window._back, Key.Escape);
            await Settle();
            Check("serviceEscape", window._page == Page.Practice && store.Current.TranslationBackend == TranslationBackendKind.Free);
            store.Update(s => s with { QuickBarHotkey = new AppSettings().QuickBarHotkey }, AppPaths.SettingsFile);
            window.MaxHeight = 620;
            window.Width = 560;
            await Settle();
            App.RenderToPng((FrameworkElement)window.Content, Path.Combine(directory, "practice.png"));
            await Click(window._next);
            Check("completed", !window.IsVisible && AppSettings.Load(AppPaths.SettingsFile).OnboardingCompleted);
            stage = "skip";
            var empty = new SettingsStore(initial);
            window = new OnboardingWindow(empty, true, shell) { ShowActivated = false };
            window.Show();
            await Settle();
            await Click(window._next);
            Check("skip", empty.Current == (initial with { OnboardingCompleted = true }));
            stage = "replay";
            store.Update(s => s with { OnboardingCompleted = false }, AppPaths.SettingsFile);
            bytes = File.ReadAllBytes(AppPaths.SettingsFile);
            var count = changes;
            settings = new SettingsWindow(store) { ShowActivated = false, Width = 660, Shell = shell };
            settings.Show();
            settings.JumpToItem("about.onboarding");
            await Settle();
            var replay = settings.Dispatcher.InvokeAsync(() =>
            {
                var guide = settings.OwnedWindows.OfType<OnboardingWindow>().Single();
                try
                {
                    var local = guide._practice;
                    local.Query.Text = "会议";
                    Check("replay", !local.Options.IsVisible && local.ReplayHint.IsVisible && Press(local.Query, Key.Enter)
                        && local.Receiver.Text == "周五会议号：8652");
                    guide._example.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check("readOnly", guide._page == Page.Example && guide._keyBox is null);
                }
                finally { guide.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            await Click(Visible(settings).OfType<Button>().Single(b => Equals(b.Content, "重看教学")));
            await replay;
            Check("sameFile", count == changes && bytes.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)));
            stage = "settings";
            settings.JumpToItem("hotkey.quickbar");
            await Settle();
            var box = Visible(settings).OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "快速粘贴快捷键");
            Check("record", box.Focusable && Press(box, Key.Enter) && Visible(settings).OfType<TextBlock>().Any(t => t.Text.Contains("请按组合键")));
            Check("cancelKey", Press(box, Key.Escape) && box.Text == new AppSettings().QuickBarHotkey && changes == count
                && !Visible(settings).OfType<TextBlock>().Any(t => t.Text.Contains("请按组合键")));
            Check("isolated", shell.Store.Count() == before && shell.Store.CountTranslationLog() == translations);
        }
        catch (Exception failure)
        {
            // expected: use a stage and exception type only, never the query or settings.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            if (settings?.IsVisible == true) settings.Close();
            if (window?.IsVisible == true) window.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(directory, "practice.log"), log.ToString());
        }
    }
}
#endif
