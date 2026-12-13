using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

public partial class SettingsWindow
{
    private readonly TextBox _directoryBox = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _directoryState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _directoryWarning = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _undoDirectory = new() { Content = "取消待重启的切换", HorizontalAlignment = HorizontalAlignment.Left };
    private int _directoryRevision;

    // Settings always stay in the original folder, including when the app uses
    // another library. In a probe, this is the isolated settings folder.
    private static string DefaultDirectory => Path.GetDirectoryName(AppPaths.SettingsFile)!;

    private FrameworkElement DirectoryFor(SettingsItem item, ItemState state)
    {
        var box = _directoryBox;
        state.Text = box.Text = _baseline.DataDirectoryOverride;
        _textBoxes[item.Id] = box;
        InputProps.SetPlaceholder(box, "留空使用默认位置");
        AutomationProperties.SetName(box, "重启后使用的数据文件夹");
        box.TextChanged += (_, _) =>
        {
            _directoryRevision++;
            state.Text = box.Text;
            CardOf(item)?.ClearError();
            RefreshDirectory();
        };
        var browse = new Button { Content = "浏览…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择空文件夹或已有的拾语数据文件夹",
                InitialDirectory = AppPaths.DataDirectory,
            };
            if (dialog.ShowDialog(this) == true) box.Text = dialog.FolderName;
        };
        var apply = new Button { Content = "应用", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        apply.Click += async (_, _) => await ApplyDirectoryAsync(item, apply);
        _undoDirectory.SetResourceReference(StyleProperty, "FlyoutButton");
        _undoDirectory.Click += async (_, _) =>
        {
            box.Text = DataLocation.Same(AppPaths.DataDirectory, DefaultDirectory) ? "" : AppPaths.DataDirectory;
            await ApplyDirectoryAsync(item, apply);
        };
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(apply);
        row.Children.Add(browse);
        row.Children.Add(box);
        foreach (var line in new[] { _directoryState, _directoryWarning })
        {
            line.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
            AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        }
        _directoryState.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        _directoryWarning.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
        _directoryWarning.Margin = new Thickness(0, 6, 0, 0);
        RefreshDirectory();
        return new StackPanel { Children = { _directoryState, _undoDirectory, row, _directoryWarning } };
    }

    private void RefreshDirectory()
    {
        var saved = DataLocation.Resolve(_store.Current.DataDirectoryOverride, DefaultDirectory);
        var draft = DataLocation.Resolve(_directoryBox.Text, DefaultDirectory);
        var pending = saved is not null && !DataLocation.Same(saved, AppPaths.DataDirectory);
        var status = $"当前使用：{AppPaths.DataDirectory}";
        if (pending) status += $"\n重启后使用：{saved}";
        if (draft is null || saved is null || !DataLocation.Same(saved, draft))
            status += "\n输入框中的修改尚未应用。";
        _directoryState.Text = status;
        _undoDirectory.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        var synced = CloudSyncedPaths.DetectSyncFolder(draft ?? _directoryBox.Text);
        _directoryWarning.Visibility = synced is null ? Visibility.Collapsed : Visibility.Visible;
        _directoryWarning.Text = synced is null ? "" : SyncWarning(synced);
    }

    private static string SyncWarning(string folder)
        => $"此位置在「{folder}」里，未加密的剪贴板历史可能被同步到云端。";

    private async Task ApplyDirectoryAsync(SettingsItem item, Button apply)
    {
        if (!apply.IsEnabled || !_directoryBox.IsVisible) return;
        var card = CardOf(item)!;
        card.ClearError();
        var target = DataLocation.Resolve(_directoryBox.Text, DefaultDirectory);
        if (target is null)
        {
            card.ShowError("请输入文件夹的完整路径，或留空使用默认位置。");
            return;
        }

        var saved = _store.Current.DataDirectoryOverride;
        var revision = _directoryRevision;
        var useDefault = DataLocation.Same(target, DefaultDirectory);
        var value = useDefault ? "" : target;
        if (DataLocation.Resolve(saved, DefaultDirectory) is { } prior && DataLocation.Same(prior, target))
        {
            _directoryBox.Text = saved;
            return;
        }
        apply.IsEnabled = _undoDirectory.IsEnabled = false;
        try
        {
            LibrarySwitch? change = null;
            if (!DataLocation.Same(target, AppPaths.DataDirectory))
            {
                var warning = CloudSyncedPaths.DetectSyncFolder(target) is { } synced ? "\n" + SyncWarning(synced) : "";
                var message = new TextBlock
                {
                    Text = $"重启后使用：{target}\n已有库会直接打开，空文件夹会建立新库。不会搬移或删除原来的数据。"
                        + "要迁移历史，请先导出备份，切换后再导入。" + warning,
                    TextWrapping = TextWrapping.Wrap,
                };
                message.SetResourceReference(StyleProperty, "ContentDialogBody");
                var body = new ScrollViewer { Content = message, MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                if (ContentDialog.Show(this, "更改数据位置", body,
                        new ContentDialogButton("取消", IsCancelFocus: true),
                        new ContentDialogButton("重启后切换", ContentDialogButtonStyle.Accent)) != 1) return;

                if (!_directoryBox.IsVisible || revision != _directoryRevision) return;
                var source = AppPaths.DataDirectory;
                var home = DefaultDirectory;
                var plan = await Task.Run(() => LibraryStartup.PrepareSwitch(source, target, home, LibraryFileId.Read));
                if (!_directoryBox.IsVisible || revision != _directoryRevision) return;
                if (plan.Change is null)
                {
                    card.ShowError(plan.Error!);
                    return;
                }
                change = plan.Change;
            }

            if (_store.Current.DataDirectoryOverride != saved)
            {
                card.ShowError("保存的数据位置已更改，请核对后重新应用。");
                return;
            }
            _store.Update(latest => change is null
                ? latest with { DataDirectoryOverride = value, PendingLibrary = null }
                : change.ApplyTo(latest, DefaultDirectory), AppPaths.SettingsFile);
            _directoryBox.Text = value;
            RefreshDirectory();
        }
        catch (SettingsSaveException failure)
        {
            card.ShowError(failure.Message + " 可以重试。");
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.SettingsSaveFailed, failure);
            card.ShowError("无法应用这个位置，请检查文件夹后重试。");
        }
        finally
        {
            apply.IsEnabled = _undoDirectory.IsEnabled = true;
        }
    }
}
