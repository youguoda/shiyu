using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// Regressions for the remaining LOW-severity audit findings in the bar and
/// backup UI:
/// appa01-F004 (import password dialog's empty-password hint was detached),
/// appa01-F005 (failed tray action's ✗ never restored and leaked across
/// reopen), appa02-F002 (unpinned focus-loss hide left Ctrl key hints on), and
/// appa02-F003 (LeftCtrl/RightCtrl were swallowed when a ButtonBase had focus).
/// </summary>
[Collection(nameof(StaHost))]
public sealed class LowSeverityBarBackupSlopRegressionTests(StaHost ui)
{
    // Input and capture paths stay unreachable; these tests never send keys
    // or touch the real clipboard.
    private sealed class NoInput : IHistoryClipboard, ICapturePlatform
    {
        public uint SequenceNumber() => throw new InvalidOperationException();
        public uint ClipboardSequenceNumber() => throw new InvalidOperationException();
        public string? ReadClipboardText() => throw new InvalidOperationException();
        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public ClipboardBackup? Backup() => throw new InvalidOperationException();
        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool OwnsClipboard() => throw new InvalidOperationException();
        public void SendCopyKeystroke() => throw new InvalidOperationException();
        public void SendPasteKeystroke() => throw new InvalidOperationException();
        public bool ModifiersHeld() => throw new InvalidOperationException();
        public void Wait(TimeSpan duration) => throw new InvalidOperationException();
        public bool SetText(string text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    private static BarWindow NewBar(EntryStore store)
    {
        var io = new NoInput();
        return new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io),
            new AppSettings { ActionSound = false }, new FileTypeIcons());
    }

    // Pumps the dispatcher long enough for one-second feedback timers to tick.
    // ContextIdle is below Background (where the feedback timers live), so the
    // restore ticks run before this frame exits.
    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ContextIdle) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }
    }

    private static UIElement ShowOffscreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = -32000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();
        return window;
    }

    // ── appa01-F004: import dialog must attach its hint ─────────────────────

    [Fact]
    public Task Import_password_dialog_shows_its_empty_password_hint_in_the_dialog_root() => ui.Run(() =>
    {
        var owner = new Window { Width = 200, Height = 120 };
        ShowOffscreen(owner);
        try
        {
            Exception? inspectionFailure = null;

            void Inspect()
            {
                var dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.Title == "备份的口令");
                if (dialog is null)
                {
                    // The modal loop has not reached idle yet: try again.
                    owner.Dispatcher.BeginInvoke((Action)Inspect, DispatcherPriority.ApplicationIdle);
                    return;
                }

                try
                {
                    var root = Assert.IsType<StackPanel>(dialog.Content);
                    // Import asks once: one password box, no confirm box, no
                    // "include key" checkbox, and exactly one hint element in
                    // the root (the old code left it detached for Import).
                    Assert.Single(root.Children.OfType<PasswordBox>());
                    Assert.Empty(root.Children.OfType<CheckBox>());
                    var hint = Assert.Single(root.Children.OfType<TextBlock>());
                    Assert.Equal(Visibility.Collapsed, hint.Visibility);
                    var row = Assert.Single(root.Children.OfType<StackPanel>());
                    var buttons = row.Children.OfType<Button>().ToArray();
                    Assert.Equal(3, buttons.Length);
                    var accept = buttons.Single(b => Equals(b.Content, "用口令导入"));
                    var skip = buttons.Single(b => Equals(b.Content, "无口令导入"));

                    accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, hint.Visibility);
                    Assert.Equal("口令不能为空——不需要加密请点「无口令导入」。", hint.Text);
                    Assert.True(dialog.IsVisible, "empty password must not close the dialog");

                    skip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(dialog.IsVisible);
                }
                catch (Exception failure)
                {
                    inspectionFailure = failure;
                    if (dialog.IsVisible) dialog.Close();
                }
            }

            owner.Dispatcher.BeginInvoke((Action)Inspect, DispatcherPriority.ApplicationIdle);
            var answer = BackupUi.AskPassword(owner, "备份的口令", withConfirm: false,
                accept: "用口令导入", skip: "无口令导入");

            if (inspectionFailure is not null)
            {
                throw new Exception("import dialog inspection failed", inspectionFailure);
            }

            Assert.False(answer.Cancelled);
            Assert.Null(answer.Bytes);
            Assert.False(answer.IncludeKey);
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public Task Confirm_password_dialog_keeps_two_boxes_one_hint_and_validates_both_paths() => ui.Run(() =>
    {
        var owner = new Window { Width = 200, Height = 120 };
        ShowOffscreen(owner);
        try
        {
            Exception? inspectionFailure = null;
            const string secret = "correct horse";

            void Inspect()
            {
                var dialog = owner.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.Title == "为备份设置口令");
                if (dialog is null)
                {
                    owner.Dispatcher.BeginInvoke((Action)Inspect, DispatcherPriority.ApplicationIdle);
                    return;
                }

                try
                {
                    var root = Assert.IsType<StackPanel>(dialog.Content);
                    var boxes = root.Children.OfType<PasswordBox>().ToArray();
                    Assert.Equal(2, boxes.Length);
                    Assert.Single(root.Children.OfType<CheckBox>());
                    // Still one hint only: the fix must not duplicate the row.
                    var hint = Assert.Single(root.Children.OfType<TextBlock>());
                    var row = Assert.Single(root.Children.OfType<StackPanel>());
                    Assert.Equal(3, row.Children.OfType<Button>().Count());
                    var accept = row.Children.OfType<Button>().Single(b => Equals(b.Content, "加密导出"));

                    accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, hint.Visibility);
                    Assert.Equal("口令不能为空——不需要加密请点「不加密导出」。", hint.Text);
                    Assert.True(dialog.IsVisible);

                    boxes[0].Password = secret;
                    boxes[1].Password = "something else";
                    accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal("两次输入不一致。", hint.Text);
                    Assert.True(dialog.IsVisible);

                    boxes[1].Password = secret;
                    accept.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(dialog.IsVisible);
                }
                catch (Exception failure)
                {
                    inspectionFailure = failure;
                    if (dialog.IsVisible) dialog.Close();
                }
            }

            owner.Dispatcher.BeginInvoke((Action)Inspect, DispatcherPriority.ApplicationIdle);
            var answer = BackupUi.AskPassword(owner, "为备份设置口令", withConfirm: true,
                accept: "加密导出", skip: "不加密导出");

            if (inspectionFailure is not null)
            {
                throw new Exception("confirm dialog inspection failed", inspectionFailure);
            }

            Assert.False(answer.Cancelled);
            Assert.Equal(Encoding.Unicode.GetBytes(secret), answer.Bytes);
            Assert.False(answer.IncludeKey);
            if (answer.Bytes is not null) Array.Clear(answer.Bytes);
        }
        finally
        {
            owner.Close();
        }
    });

    // ── appa01-F005: failed tray action restores after ~1s ──────────────────

    [Fact]
    public Task Failed_tray_action_flashes_then_restores_its_original_glyph() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        try
        {
            var original = new TextBlock { Text = "\uE8B9" };
            var button = new Button { Content = original };

            bar.Confirm(button, false);
            Assert.Equal("✗", button.Content);
            Pump(TimeSpan.FromMilliseconds(1200));
            Assert.Same(original, button.Content);

            // Success still behaves as before.
            bar.Confirm(button, true);
            Assert.Equal("✓", button.Content);
            Pump(TimeSpan.FromMilliseconds(1200));
            Assert.Same(original, button.Content);
        }
        finally
        {
            bar.Close();
        }
    });

    [Fact]
    public Task Second_confirm_during_flash_does_not_let_the_old_timer_restore_a_stale_glyph() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        try
        {
            var original = new TextBlock { Text = "\uE8B9" };
            var button = new Button { Content = original };

            bar.Confirm(button, true);
            Assert.Equal("✓", button.Content);
            Pump(TimeSpan.FromMilliseconds(550));
            bar.Confirm(button, false);
            Assert.Equal("✗", button.Content);

            // The first timer would have fired about now; it must not bring
            // back "✓" while the failure flash is still showing.
            Pump(TimeSpan.FromMilliseconds(700));
            Assert.Equal("✗", button.Content);

            Pump(TimeSpan.FromMilliseconds(700));
            Assert.Same(original, button.Content);
        }
        finally
        {
            bar.Close();
        }
    });

    [Fact]
    public Task Failed_tray_action_restores_across_tray_close_and_reopen() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        try
        {
            var card = new BarCard { Id = 1, Kind = EntryKind.Text, Text = "sample" };
            var tray = new ActionTray { DataContext = card };
            tray.Configure(card, ["copy", "pin"]);
            tray.Open();
            StaHost.Layout(tray, 300);

            var row = Assert.Single(tray.Children.OfType<StackPanel>());
            var copy = row.Children.OfType<Button>().First();
            var expected = HoverActions.IconGlyph("copy");
            Assert.Equal(expected, Assert.IsType<TextBlock>(copy.Content).Text);

            bar.Confirm(copy, false);
            Assert.Equal("✗", copy.Content);
            tray.Close();
            Assert.Equal("✗", copy.Content);

            Pump(TimeSpan.FromMilliseconds(1200));

            // Close/Open keeps the button instances; the timer must restore
            // the real glyph instead of leaving ✗ on the reopened tray.
            Assert.Same(copy, Assert.Single(tray.Children.OfType<StackPanel>()).Children.OfType<Button>().First());
            tray.Open();
            StaHost.Layout(tray, 300);
            Assert.Equal(expected, Assert.IsType<TextBlock>(copy.Content).Text);
        }
        finally
        {
            bar.Close();
        }
    });

    // ── appa02-F002: focus-loss hide resets key hints ───────────────────────

    [Fact]
    public Task Focus_loss_hide_clears_stale_key_hints_before_the_unpinned_early_return() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        try
        {
            bar.SetKeyHints(true);
            Assert.True(bar.KeyHintsOn);
            Assert.Equal(Visibility.Visible, bar.SearchKeyBadge.Visibility);
            Assert.Equal(Visibility.Visible, bar.FavoriteKeyBadge.Visibility);
            Assert.Equal(Visibility.Visible, bar.TagKeyBadge.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.TagContent.Visibility);

            // This is the path the unpinned OnLostFocus early return takes;
            // before the fix it returned without resetting hint state.
            bar.HideAfterFocusLost();

            Assert.False(bar.KeyHintsOn);
            Assert.Equal(Visibility.Collapsed, bar.SearchKeyBadge.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.FavoriteKeyBadge.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.TagKeyBadge.Visibility);
            Assert.Equal(Visibility.Visible, bar.TagContent.Visibility);
        }
        finally
        {
            bar.Close();
        }
    });

    // ── appa02-F003: Ctrl hints reach SetKeyHints with a ButtonBase focused ─

    [Fact]
    public Task Ctrl_key_hints_activate_and_release_while_focus_is_on_a_toggle_button() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        var host = new Window { Width = 100, Height = 100 };
        try
        {
            ShowOffscreen(host);
            var source = PresentationSource.FromVisual(host)!;

            Assert.IsAssignableFrom<ButtonBase>(bar.KindChipText);
            Assert.IsAssignableFrom<ButtonBase>(bar.FavoriteOnly);

            KeyEventArgs Press(UIElement origin, Key key, RoutedEvent routedEvent)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                {
                    RoutedEvent = routedEvent,
                    Source = origin,
                };
                origin.RaiseEvent(args);
                return args;
            }

            foreach (var origin in new UIElement[] { bar.KindChipText, bar.FavoriteOnly })
            {
                bar.SetKeyHints(false);
                var down = Press(origin, Key.LeftCtrl, Keyboard.PreviewKeyDownEvent);
                Assert.True(bar.KeyHintsOn, $"Ctrl hints should appear when {origin.GetType().Name} has focus");
                Assert.False(down.Handled);
                Assert.Equal(Visibility.Visible, bar.SearchKeyBadge.Visibility);
                Assert.Equal(Visibility.Visible, bar.FavoriteKeyBadge.Visibility);
                Assert.Equal(Visibility.Visible, bar.TagKeyBadge.Visibility);
                Assert.Equal(Visibility.Collapsed, bar.TagContent.Visibility);

                // Releasing Ctrl (preview key-up) still clears the hints.
                Press(origin, Key.LeftCtrl, Keyboard.PreviewKeyUpEvent);
                Assert.False(bar.KeyHintsOn);
                Assert.Equal(Visibility.Collapsed, bar.SearchKeyBadge.Visibility);
                Assert.Equal(Visibility.Visible, bar.TagContent.Visibility);
            }

            bar.SetKeyHints(false);
            Press(bar.KindChipText, Key.RightCtrl, Keyboard.PreviewKeyDownEvent);
            Assert.True(bar.KeyHintsOn);
            Press(bar.KindChipText, Key.RightCtrl, Keyboard.PreviewKeyUpEvent);
            Assert.False(bar.KeyHintsOn);
        }
        finally
        {
            bar.Close();
            host.Close();
        }
    });

    [Fact]
    public Task Button_focused_letters_and_commands_still_take_the_button_owned_route() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var bar = NewBar(store);
        var host = new Window { Width = 100, Height = 100 };
        try
        {
            ShowOffscreen(host);
            var source = PresentationSource.FromVisual(host)!;

            KeyEventArgs Args(UIElement origin, Key key) =>
                new(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                    Source = origin,
                };

            // A focused kind chip still owns Enter/Space/F6/plain letters and
            // Ctrl+letter chords: RouteCommandKey keeps returning true, so the
            // bar does not fall through to unrelated card shortcuts.
            foreach (var key in new[] { Key.Enter, Key.Space, Key.F6, Key.P, Key.C, Key.S })
            {
                var args = Args(bar.KindChipText, key);
                Assert.True(bar.RouteCommandKey(args), $"{key} should remain button-owned");
            }

            var enter = Args(bar.KindChipText, Key.Enter);
            Assert.True(bar.RouteCommandKey(enter));
            Assert.False(enter.Handled, "plain Enter is left for the button to activate");

            // The exemption is only for LeftCtrl/RightCtrl: they are not
            // command keys and fall through to the hint branch.
            foreach (var ctrl in new[] { Key.LeftCtrl, Key.RightCtrl })
            {
                var args = Args(bar.KindChipText, ctrl);
                Assert.False(bar.RouteCommandKey(args), $"{ctrl} should not be captured as a command key");
                Assert.False(args.Handled);
            }

            // A non-button origin never enters the button command route.
            var fromSearch = Args(bar.SearchBox, Key.P);
            Assert.False(bar.RouteCommandKey(fromSearch));
        }
        finally
        {
            bar.Close();
            host.Close();
        }
    });
}
