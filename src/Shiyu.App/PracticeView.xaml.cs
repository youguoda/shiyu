using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class PracticeView : UserControl, IDisposable
{
    private readonly OnboardingPractice _practice = new();
    private long? _pressed;
    internal bool Composing { get; private set; }

    internal PracticeView(bool firstRun)
    {
        InitializeComponent();
        Options.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        ReplayHint.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;
        CommandManager.AddPreviewCanExecuteHandler(Query, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Copy && e.Command != ApplicationCommands.Cut
                && e.Command != ApplicationCommands.Paste) return;
            e.CanExecute = false;
            e.Handled = true;
        });
        DataObject.AddCopyingHandler(Query, (_, e) => e.CancelCommand());
        DataObject.AddPastingHandler(Query, (_, e) => e.CancelCommand());
        Query.TextChanged += (_, _) => Search();
        TextCompositionManager.AddPreviewTextInputStartHandler(Query, (_, _) => Composing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(Query, (_, e) =>
            Composing = e.TextComposition.CompositionText.Length != 0 || e.TextComposition.Text.Length != 0);
        TextCompositionManager.AddPreviewTextInputHandler(Query, (_, _) => Composing = false);
        Query.LostKeyboardFocus += (_, _) => Composing = false;
        PreviewKeyDown += OnPracticeKey;
        Results.PreviewMouseLeftButtonDown += (_, e) => _pressed = RowAt(e)?.Id;
        Results.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var id = _pressed;
            _pressed = null;
            if (id is not null && RowAt(e)?.Id == id && !Composing)
            {
                Receive(id.Value);
            }
        };
        Search();
    }

    private Entry? RowAt(MouseEventArgs e)
        => e.OriginalSource is DependencyObject hit && ItemsControl.ContainerFromElement(Results, hit)
            is ListBoxItem { DataContext: Entry row } ? row : null;

    internal void ShowShortcut(SettingsStore store)
    {
        var key = KeyMap.Combination(HotkeyAction.QuickBar, store.Current);
        Shortcut.Text = store.HotkeyStatusFor(HotkeyAction.QuickBar) switch
        {
            HotkeyStatus.Active => $"日常使用：复制后，在输入框按 {key} 呼出窄条，搜到后按 Enter 贴回。",
            HotkeyStatus.Unavailable => $"{key} 未能注册。右键托盘图标选「快速粘贴」，或在设置里换键。",
            HotkeyStatus.Unset => "未设置快捷键。复制后，右键托盘图标选「快速粘贴」呼出窄条。",
            _ => $"快速粘贴设为 {key}，未验证注册状态。也可右键托盘图标选「快速粘贴」。",
        };
    }

    private void Search()
    {
        _pressed = null;
        var rows = _practice.Search(Query.Text);
        Results.ItemsSource = rows;
        Results.SelectedIndex = rows.Count > 0 ? 0 : -1;
        NoMatches.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Receiver.Text = "结果会贴在这里";
        Feedback.Text = rows.Count == 0 ? "换个关键词试试。" : "↑ ↓ 选择，Enter 贴到练习框";
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
    }

    private void Receive(long id)
    {
        var found = _practice.TryReceive(id);
        if (_practice.Received is not { } text) return;
        Receiver.Text = text;
        Feedback.Text = found ? "找回成功！" : "这条不是周五会议号，再试一次。";
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, found ? "Brush.Success" : "Brush.TextSecondary");
    }

    private void OnPracticeKey(object sender, KeyEventArgs e)
    {
        if (Composing || e.Key == Key.ImeProcessed) return;
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Query.Focus();
            Query.SelectAll();
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is Button) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!e.IsRepeat && Results.SelectedItem is Entry entry) Receive(entry.Id);
        }
        else if (e.Key is Key.Up or Key.Down && Results.Items.Count > 0 && e.OriginalSource == Query)
        {
            e.Handled = true;
            Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, Results.Items.Count - 1);
        }
    }

    public void Dispose() => _practice.Dispose();
}
