using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>Only shown before the clipboard and background work start.
/// Never fall back to a different history on dismissal.</summary>
internal sealed partial class LibraryRecoveryWindow : Window
{
    private readonly LibraryStartup _startup;
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Danger, IsClosable = false };
    private readonly Button _exit = new() { Content = "退出拾语", IsCancel = true };
    private readonly Button _retry = new() { Content = "重试启动" };
    private readonly Button _previous = new() { Content = "返回上一个库" };
    private readonly Button _choose = new() { Content = "选择已有库…" };
    private readonly WrapPanel _actions = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private LibraryOpenResult? _opened;
    private bool _busy;

    // Called once, after the instance lock and settings read, before any
    // settings subscribers exist. Only the library work may leave the STA.
    // Join it before recovery, so no second open races an unfinished migration.
    internal static LibraryOpenResult OpenInitial(Func<LibraryOpenResult> open, Action prepareTheme)
    {
        var opening = Task.Run(open);
        try
        {
            prepareTheme();
        }
        catch (Exception themeFailure)
        {
            // expected: no confirmed data directory or log sink yet. Join
            // the worker and propagate both failures to the startup handler.
            try
            {
                opening.GetAwaiter().GetResult().Store?.Dispose();
            }
            catch (Exception libraryFailure)
            {
                throw new AggregateException(themeFailure, libraryFailure);
            }
            throw;
        }
        return opening.GetAwaiter().GetResult();
    }

    internal static LibraryOpenResult? Resolve(LibraryStartup startup, LibraryOpenResult result)
    {
        if (result.Store is not null) return result;
        var window = new LibraryRecoveryWindow(startup, result);
        window.ShowDialog();
        return window._opened;
    }

    private LibraryRecoveryWindow(LibraryStartup startup, LibraryOpenResult failure)
    {
        _startup = startup;
        Title = "拾语 · 无法打开历史库";
        Width = 520;
        MinWidth = 360;
        MinHeight = 260;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 40);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "Brush.Background");
        SetResourceReference(TextElement.ForegroundProperty, "Brush.Text");
        SetResourceReference(TextElement.FontFamilyProperty, "Font.Ui");
        SetResourceReference(TextElement.FontSizeProperty, "Type.Body");

        var root = new DockPanel { Margin = new Thickness(20) };
        var body = new StackPanel();
        DockPanel.SetDock(_actions, Dock.Bottom);
        root.Children.Add(_actions);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        ShowFailure(failure);
        body.Children.Add(_error);
        void Line(string text) => body.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
        });
        Line($"启动位置：{failure.Directory}");
        Line("拾语尚未开始记录。恢复原位置后可重试。改用已有库会保存选择，不会搬移、合并或删除其他库。");
        if (startup.PreviousDirectory is { } previous) Line($"上一个库：{previous}");
        else _previous.Visibility = Visibility.Collapsed;

        foreach (var button in new[] { _exit, _previous, _choose, _retry })
        {
            button.Margin = new Thickness(6, 12, 0, 0);
            button.Padding = new Thickness(12, 5, 12, 5);
            AutomationProperties.SetName(button, (string)button.Content);
            _actions.Children.Add(button);
        }
        _retry.SetResourceReference(StyleProperty, "AccentButton");
        _exit.Click += (_, _) => Close();
        _retry.Click += async (_, _) => await TryOpen("重试启动", _startup.Open);
        _previous.Click += async (_, _) => await TryOpen("返回上一个库", _startup.ReturnToPrevious);
        _choose.Click += async (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择包含 history.db 的拾语数据文件夹" };
            if (dialog.ShowDialog(this) != true) return;
            var folder = dialog.FolderName;
            var warning = CloudSyncedPaths.DetectSyncFolder(folder) is { } sync
                ? $"\n此位置在「{sync}」里，未加密的历史可能同步到云端。" : "";
            if (ContentDialog.Show(this, "使用这个历史库？", $"将从这里打开历史并继续记录：\n{folder}{warning}",
                new ContentDialogButton("取消", IsCancelFocus: true),
                new ContentDialogButton("使用已有库", ContentDialogButtonStyle.Accent)) == 1)
                await TryOpen("选择已有库", () => _startup.ChooseExisting(folder));
        };
        Loaded += (_, _) =>
        {
            FocusManager.SetFocusedElement(this, _exit);
            if (IsActive) _exit.Focus();
        };
        Closing += (_, e) => e.Cancel |= _busy;
    }

    private void ShowFailure(LibraryOpenResult failure, string action = "启动")
    {
        _error.Severity = InfoBarSeverity.Danger;
        _error.Title = action + "失败";
        _error.Message = failure.Error!;
        _error.IsOpen = true;
    }

    private async Task TryOpen(string action, Func<LibraryOpenResult> operation)
    {
        if (_busy) return;
        _busy = true;
        _actions.IsEnabled = false;
        _error.Severity = InfoBarSeverity.Info;
        _error.Title = "正在检查历史库";
        _error.Message = "检查完成前不会开始记录。";
        LibraryOpenResult result;
        try { result = await Task.Run(operation); }
        finally
        {
            _busy = false;
            _actions.IsEnabled = true;
        }
        if (result.Store is null)
        {
            ShowFailure(result, action);
            if (IsActive) _exit.Focus();
            return;
        }
        _opened = result;
        Close();
    }
}
