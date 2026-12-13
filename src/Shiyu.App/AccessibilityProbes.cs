#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

// The real WPF controls and their peers. Only the OS preference snapshot
// is synthetic. Do not activate Narrator, change Windows or send input.
internal static class AccessibilityProbes
{
    private static AutomationPeer Peer(UIElement control) =>
        UIElementAutomationPeer.CreatePeerForElement(control) ?? throw new InvalidOperationException();

    private static string ColorOf(Brush brush) => (brush as SolidColorBrush)?.Color.ToString() ?? "none";

    private static IEnumerable<Button> VisibleButtons(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { IsVisible: false } or UIElement { Opacity: 0 }) continue;
            if (child is Button button) yield return button;
            else foreach (var item in VisibleButtons(child)) yield return item;
        }
    }

    internal static async void Run(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        void Check(string key, bool ok) => log.AppendLine($"{key}={ok}");
        var stage = "start";
        using var store = EntryStore.Open(":memory:");
        var io = new PasteFixture();
        var data = new AppSettings { BarPinned = false, BarEdgeDock = false, PreviewOnHover = false, AutoCopyTranslation = false };
        var settingsStore = new SettingsStore(data);
        var theme = shell.Theme;
        var card = new BarCard { Kind = EntryKind.Text, Text = "example", Id = 1 };
        var anchor = new ScreenRect(100, 100, 300, 170);
        BarWindow? bar = null;
        LibraryWindow? library = null;
        SettingsWindow? settings = null;
        PanelWindow? panel = null;
        ReverseInputWindow? reverse = null;
        PreviewWindow? preview = null;
        BadgeWindow? badge = null;
        GroupManagerWindow? groups = null;
        try
        {
            var saved = File.ReadAllBytes(AppPaths.SettingsFile);
            theme.ProbePreferences(null, true);
            theme.Apply(AppTheme.Light);
            store.Append("normal", null, DateTimeOffset.UtcNow);
            var pinned = store.Append("saved", null, DateTimeOffset.UtcNow);
            store.SetPinned(pinned.Id, true);
            store.SetFavorite(pinned.Id, true);
            bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), data, shell.FileIcons, shell.FileProbe);
            library = new LibraryWindow(store, io, shell.Images, _ => throw new NotSupportedException(), shell.Icons, () => data);
            settings = new SettingsWindow(settingsStore);
            panel = new PanelWindow(shell.Hotkeys!, io, () => throw new NotSupportedException(), data);
            reverse = new ReverseInputWindow(data, () => throw new NotSupportedException(),
                new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { });
            preview = new PreviewWindow(shell.FileIcons, shell.FileProbe) { TryReservePin = () => true };
            badge = new BadgeWindow();
            groups = new GroupManagerWindow(store);
            Window[] windows = [bar, preview, panel, reverse, library, settings];
            foreach (var w in windows.Append(badge).Append(groups))
            {
                w.ShowActivated = false;
                w.IsHitTestVisible = false;
                w.Opacity = 0;
                if (w != preview) w.Show();
            }
            preview.ShowFor(card, anchor, false, ZBand.Topmost);
            preview.Opacity = 0;
            settings.JumpToItem("look.content-size");
            library.EntryList.SelectedIndex = 0;
            await SurfaceLayoutProbes.Settle();
            stage = "peers";
            foreach (var w in windows)
            {
                var buttons = VisibleButtons(w).ToArray();
                bool Named(Button b) => Peer(b).GetName().Any(c => char.IsLetterOrDigit(c));
                var missing = buttons.Where(b => !Named(b)).ToArray();
                log.AppendLine($"peers|window={w.GetType().Name}|count={buttons.Length}|missing={string.Join(",", missing.Select(b => b.Name + ":" + b.Content?.GetType().Name))}");
                Check("names." + w.GetType().Name, buttons.Length > 0 && missing.Length == 0);
            }
            Check("history", Peer(library.PinButton).GetItemStatus() == "已置顶"
                && Peer(library.FavoriteButton).GetItemStatus() == "已收藏");
            library.Width = 720;
            await SurfaceLayoutProbes.Settle();
            Check("narrow", SurfaceLayoutProbes.Inside(library.HistoryCommands, library.PinButton, library.FavoriteButton,
                library.TagButton, library.DeleteButton, library.MoreButton) && library.FavoriteLabel.Text == "取消收藏");
            library.Width = 1100;
            library.EntryList.SelectedItems.Add(library.EntryList.Items[1]);
            await SurfaceLayoutProbes.Settle();
            Check("mixed", Peer(library.PinButton).GetItemStatus() == "部分已置顶"
                && Peer(library.FavoriteButton).GetItemStatus() == "部分已收藏" && library.PinLabel.Text == "置顶");
            library.EntryList.SelectedIndex = -1;
            Check("empty", Peer(library.PinButton).GetItemStatus() == "未选择条目"
                && Peer(library.FavoriteButton).GetItemStatus() == "未选择条目");
            library.EntryList.SelectedIndex = 1;
            Check("normal", Peer(library.PinButton).GetItemStatus() == "未置顶"
                && Peer(library.FavoriteButton).GetItemStatus() == "未收藏");
            library.EntryList.SelectedItems.Add(library.EntryList.Items[0]);
            Check("opposite", Peer(library.PinButton).GetItemStatus() == "部分已置顶"
                && Peer(library.FavoriteButton).GetItemStatus() == "部分已收藏" && library.FavoriteLabel.Text == "收藏");
            void SelectBoth()
            {
                library.EntryList.SelectedIndex = -1;
                library.EntryList.SelectedIndex = 0;
                library.EntryList.SelectedItems.Add(library.EntryList.Items[1]);
            }
            SelectBoth();
            library.FavoriteButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await SurfaceLayoutProbes.Settle();
            Check("addAll", store.Recent(2).Count(e => e.Favorite) == 2);
            SelectBoth();
            Check("removeLabel", Peer(library.FavoriteButton).GetName().StartsWith("取消收藏", StringComparison.Ordinal));
            library.FavoriteButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await SurfaceLayoutProbes.Settle();
            Check("removeAll", store.Recent(2).All(e => !e.Favorite));
            SelectBoth();
            library.PinButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await SurfaceLayoutProbes.Settle();
            SelectBoth();
            await SurfaceLayoutProbes.Settle();
            Check("pinAll", store.Recent(2).Count(e => e.IsPinned) == 2 && Peer(library.PinButton).GetItemStatus() == "已置顶"
                && VisibleButtons(library.DetailBody).Any(b => Peer(b).GetName() == "取消置顶 2 条"));
            library.PinButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await SurfaceLayoutProbes.Settle();
            Check("unpinAll", store.Recent(2).All(e => !e.IsPinned));
            Button[] pins = [bar.PinToggle, preview.PinButton, panel.PinButton, reverse.PinButton];
            Check("unpinned", pins.All(b => Peer(b).GetItemStatus() == "未钉住"));
            bar.ApplySettings(data with { BarPinned = true });
            foreach (var pin in pins.Skip(1)) pin.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await SurfaceLayoutProbes.Settle();
            Check("pinned", pins.All(b => Peer(b).GetItemStatus() == "已钉住" && Peer(b).GetName().Contains("取消")));

            stage = "error";
            panel.ProbeAccessibleError();
            var error = Peer(panel.ErrorBar);
            await SurfaceLayoutProbes.Settle();
            Check("alert", error.GetName() == "错误：连接失败。请重试" && error.GetLiveSetting() == AutomationLiveSetting.Assertive);
            panel.ErrorBar.Title = "服务繁忙";
            await SurfaceLayoutProbes.Settle();
            Check("title", error.GetName() == "错误：服务繁忙。请重试");
            panel.ErrorBar.IsOpen = false;
            await SurfaceLayoutProbes.Settle();
            Check("closed", !panel.ErrorBar.IsVisible || !error.IsControlElement());
            panel.ErrorBar.IsOpen = true;
            await SurfaceLayoutProbes.Settle();
            Check("reopen", error.IsControlElement() && error.GetName() == "错误：服务繁忙。请重试");
            Check("live", panel.ErrorBar.ProbeAnnouncements == 3);
            panel.ErrorBar.Title = "未送达";
            panel.ErrorBar.Message = "新说明";
            panel.ErrorBar.IsOpen = false;
            await SurfaceLayoutProbes.Settle();
            Check("noStale", panel.ErrorBar.ProbeAnnouncements == 3 && error.GetName() == string.Empty);
            panel.ErrorBar.IsOpen = true;
            panel.ErrorBar.Title = "已恢复";
            panel.ErrorBar.Message = "可以重试";
            panel.ErrorBar.Severity = InfoBarSeverity.Success;
            await SurfaceLayoutProbes.Settle();
            Check("coalesce", panel.ErrorBar.ProbeAnnouncements == 4 && error.GetName() == "成功：已恢复。可以重试"
                && error.GetLiveSetting() == AutomationLiveSetting.Polite);

            stage = "contrast";
            var black = new ContrastColors("#FF000000", "#FFFFFFFF", "#FF00FFFF", "#FF000000");
            var white = new ContrastColors("#FFFFFFFF", "#FF000000", "#FF000080", "#FFFFFFFF");
            preview.ProbeSetDraft("unsaved");
            preview.EditHost.Select(1, 4);
            var opacity = preview.EditHost.SelectionOpacity;
            var ink = ColorOf(preview.EditHost.SelectionTextBrush);
            foreach (var (key, colors) in new[] { ("black", black), ("white", white) })
            {
                theme.ProbePreferences(colors, true);
                theme.Apply(key == "black" ? AppTheme.Light : AppTheme.Dark);
                theme.ApplyContentSize(key == "black" ? ContentFontSize.Larger : ContentFontSize.Standard);
                await SurfaceLayoutProbes.Settle();
                Brush[] backgrounds = [bar.Shell.Background, panel.Shell.Background, reverse.Shell.Background,
                    preview.Root.Background, library.RootGrid.Background, ((Grid)settings.Content).Background];
                Check(key + ".opaque", backgrounds.All(b => ColorOf(b) == colors.Window));
                Check(key + ".group", ColorOf(groups.Background) == colors.Window
                    && ColorOf(groups.Foreground) == colors.WindowText);
                Check(key + ".ink", windows.All(w => ColorOf(System.Windows.Documents.TextElement.GetForeground(w)) == colors.WindowText)
                    && ColorOf(bar.PinGlyph.Foreground) == colors.WindowText && ColorOf(panel.PinGlyphFull.Foreground) == colors.WindowText);
                Check(key + ".pair", settings.ProbeHighlightPair(colors) && ColorOf(badge.Tile.Background) == colors.Highlight
                    && ColorOf(badge.Glyph.Foreground) == colors.HighlightText);
                Check(key + ".focus", ColorOf((Brush)bar.FindResource("Brush.FocusOuter")) == colors.WindowText
                    && ColorOf((Brush)bar.FindResource("Brush.FocusInner")) == colors.Window);
                TextBoxBase[] inputs = [bar.SearchBox, preview.EditHost, panel.TranslatedText, reverse.InputBox, library.SearchBox];
                Check(key + ".selection", inputs.All(b => ColorOf(b.SelectionBrush) == colors.Highlight
                    && ColorOf(b.SelectionTextBrush) == colors.HighlightText && b.SelectionOpacity == 1));
                Check(key + ".draft", preview.ProbeDraftTextIs("unsaved") && preview.ProbePinned && preview.EditHost.SelectedText == "nsav");
            }
            theme.ProbePreferences(null, true);
            await SurfaceLayoutProbes.Settle();
            Check("restore", ThemeManager.CurrentIsDark && ColorOf(bar.PinGlyph.Foreground) == DesignTokens.Dark.Colors["Accent"]
                && settingsStore.Current == data);
            Check("normalSelection", preview.EditHost.SelectionOpacity == opacity && ColorOf(preview.EditHost.SelectionTextBrush) == ink);
            theme.Apply(AppTheme.System);
            theme.ProbePreferences(black, true);
            theme.ProbePreferences(null, true);
            Check("follow", ThemeManager.CurrentIsDark == ThemeManager.SystemPrefersDark());
            theme.Apply(AppTheme.Light);
            var sameName = black with { Highlight = "#FFFFFF00" };
            theme.ProbePreferences(black, true);
            theme.ProbePreferences(sameName, true);
            await SurfaceLayoutProbes.Settle();
            Check("recolor", settings.ProbeHighlightPair(sameName));
            theme.ProbePreferences(null, true);
            stage = "motion";
            var dismissals = 0;
            badge.Dismissed += () => dismissals++;
            badge.ProbeFade();
            var stamp = new HandoverText();
            stamp.Yield();
            var tray = new ActionTray { DataContext = card };
            tray.Configure(card, ["copy"]);
            tray.Open();
            var grid = new Grid();
            SettingsWindow.ProbePulse(grid);
            var host = (Grid)settings.Content;
            var busy = BackupUi.BusyIndicator();
            host.Children.Add(busy);
            var wasBusy = busy.IsIndeterminate && busy.Visibility == Visibility.Visible;
            var work = ScreenGeometry.WorkAreaAt(default);
            bar.ProbeStartSlide(work.Top + 75);
            Check("started", preview.ProbePinned && grid.Children.OfType<Border>().Any(b => b.HasAnimatedProperties)
                && stamp.HasAnimatedProperties && tray.HasAnimatedProperties && badge.IsVisible && bar.ProbeDockSliding);
            theme.ProbePreferences(null, false);
            var quiet = BackupUi.BusyIndicator();
            host.Children.Add(quiet);
            Check("busyOff", wasBusy && !busy.IsIndeterminate && !quiet.IsIndeterminate
                && busy.Visibility == Visibility.Collapsed && quiet.Visibility == Visibility.Collapsed);
            Check("stopBar", !bar.ProbeDockSliding && MonitorProbes.RectOf(bar).Top == work.Top + 75);
            bar.ProbeStartSlide(work.Top + 120);
            Check("instantBar", !bar.ProbeDockSliding && MonitorProbes.RectOf(bar).Top == work.Top + 120);
            Check("stopFade", !badge.IsVisible && dismissals == 1);
            Check("stopTray", stamp.Opacity == 0 && tray.Opacity == 1 && !stamp.HasAnimatedProperties && !tray.HasAnimatedProperties);
            Check("stopPulse", grid.Children.OfType<Border>().All(b => !b.HasAnimatedProperties));
            stamp.Return();
            tray.Close();
            Check("instantTray", stamp.Opacity == 1 && tray.Opacity == 0 && !tray.IsHitTestVisible && !stamp.HasAnimatedProperties && !tray.HasAnimatedProperties);
            badge.Show();
            badge.ProbeFade();
            Check("instantBadge", !badge.IsVisible && dismissals == 2);
            preview.ProbeSetDraft(card.Text);
            preview.TakeDown(force: true);
            Check("instantHide", !preview.IsVisible && !preview.HasAnimatedProperties);
            await SurfaceLayoutProbes.Settle();
            preview.ShowFor(card, anchor, false, ZBand.Topmost);
            var second = new ScreenRect(440, 300, 660, 360);
            preview.ShowFor(card, second, true, ZBand.Topmost);
            var landed = MonitorProbes.RectOf(preview);
            var noSlide = !preview.ProbeSliding;
            preview.ShowFor(card, second, false, ZBand.Topmost);
            Check("instantMove", noSlide && landed == MonitorProbes.RectOf(preview));
            Check("durations", Motion.Double(1).Duration.TimeSpan == TimeSpan.Zero && Motion.Fade(0, true).Duration.TimeSpan == TimeSpan.Zero);
            theme.ProbePreferences(null, true);
            Check("resume", Motion.Double(1).Duration.TimeSpan > TimeSpan.Zero);
            Check("busyOn", busy.IsIndeterminate && busy.Visibility == Visibility.Visible && quiet.IsIndeterminate);
            preview.ShowFor(card, anchor, true, ZBand.Topmost);
            var sliding = preview.ProbeSliding;
            theme.ProbePreferences(null, false);
            var stopped = MonitorProbes.RectOf(preview);
            var ended = !preview.ProbeSliding;
            preview.ShowFor(card, anchor, false, ZBand.Topmost);
            Check("stopPreview", sliding && ended && stopped == MonitorProbes.RectOf(preview));
            theme.ProbePreferences(null, true);
            preview.TakeDown();
            preview.ShowFor(card, second, false, ZBand.Topmost);
            var recycled = new HandoverText();
            recycled.Yield();
            recycled.Reset();
            theme.ProbePreferences(null, false);
            await Task.Delay(250);
            Check("recycled", recycled.Opacity == 1 && !recycled.HasAnimatedProperties && preview.IsVisible
                && MonitorProbes.RectOf(preview) == landed);
            Check("once", dismissals == 2 && preview.IsVisible && preview.ProbeDraftTextLength == 0);
            stage = "broadcast";
            foreach (var id in new[] { MessageWindow.SystemColorChangeMessage, MessageWindow.SettingChangeMessage, MessageWindow.ThemeChangedMessage })
            {
                var expected = SystemParameters.HighContrast ? SystemColors.WindowColor.ToString() : DesignTokens.Light.Colors["Surface"];
                theme.ProbePreferences(SystemParameters.HighContrast ? null : black, !UiAnimation.Allowed());
                theme.ProbeMessage(id);
                await SurfaceLayoutProbes.Settle();
                Check($"message{id}", Motion.Allowed == UiAnimation.Allowed()
                    && ColorOf((Brush)bar.FindResource("Brush.Surface")) == expected);
            }
            Check("isolated", io.Writes == 0 && io.Pastes == 0 && store.Count() == 2
                && saved.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)));
        }
        catch (Exception failure)
        {
            // expected: never put application data in probe output.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            badge?.CloseForGood();
            preview?.ProbeSetDraft(card.Text);
            preview?.Close();
            panel?.CloseForGood();
            reverse?.CloseForGood();
            groups?.Close();
            library?.Close();
            bar?.Close();
            settings?.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(directory, "accessibility.log"), log.ToString());
        }
    }
}

internal sealed partial class ThemeManager
{
    internal void ProbePreferences(ContrastColors? colors, bool animations) => RefreshPreferences(colors, animations, false);
    internal void ProbeMessage(uint id) => OnSystemMessage(new WindowMessage(id, IntPtr.Zero, IntPtr.Zero));
}

internal sealed partial class InfoBar
{
    internal int ProbeAnnouncements { get; private set; }
    partial void NoteAnnouncement() => ProbeAnnouncements++;
}

public partial class SettingsWindow
{
    internal static void ProbePulse(Grid row) => Pulse(row);

    internal bool ProbeHighlightPair(ContrastColors colors)
    {
        var selected = _segmented["look.content-size"].Single(b => b.IsChecked == true);
        return selected.Template.FindName("Chrome", selected) is Border { Background: SolidColorBrush fill }
            && fill.Color.ToString() == colors.Highlight && selected.Foreground is SolidColorBrush ink
            && ink.Color.ToString() == colors.HighlightText;
    }
}

public partial class PanelWindow
{
    internal void ProbeAccessibleError() => ShowError(new TranslationUserError(TranslationErrorKind.Security, "连接失败", "请重试", "private detail"));
}

public partial class BadgeWindow
{
    internal void ProbeFade() => FadeAway();
}

internal partial class PreviewWindow
{
    internal bool ProbeSliding => _slide?.IsEnabled == true;
}

internal partial class BarWindow
{
    internal bool ProbeDockSliding => _stopSlide is not null;
    internal void ProbeStartSlide(int top) => SlideDockTo(
        new System.Windows.Interop.WindowInteropHelper(this).Handle, MonitorProbes.RectOf(this).Left, top);
}
#endif
