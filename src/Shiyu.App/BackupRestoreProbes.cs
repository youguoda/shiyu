#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class App
{
    private void ProbeBackupSettings(AppShell shell, BackupImportResult merge, BackupImportResult replace, StringBuilder log)
    {
        if (!shell.IsProbe || shell.Clipboard is not null || DebugOverrides.ProbeDirectory is not { } root
            || !DataLocation.Same(root, Path.GetDirectoryName(AppPaths.SettingsFile)!))
            throw new InvalidOperationException();
        var owner = new Window { Width = 530, Height = 420, ShowActivated = false, ShowInTaskbar = false };
        var ui = _modules!.Settings.Backups();
        var before = File.ReadAllBytes(AppPaths.SettingsFile);
        var initial = shell.Settings;
        var changes = 0;
        void Changed(AppSettings _) => changes++;
        void Check(string name, bool ok) => log.AppendLine($"settings|{name}={ok}");
        bool Original() => changes == 0 && ReferenceEquals(initial, shell.Settings)
            && before.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile));
        Check("mergeIgnored", merge.SettingsJson is null && replace.SettingsJson is not null
            && initial.TargetLanguage != "French" && Original());
        shell.SettingsStore.Changed += Changed;
        try
        {
            owner.Show();
            owner.UpdateLayout();
            // Force only the settings replacement to fail. The history
            // transaction above has already succeeded.
            using var locked = File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var notices = 0;
            var retrying = false;
            long laterId = 0;
            void Respond()
            {
                if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(w => w.IsVisible) is not { } dialog) return;
                try
                {
                    notices++;
                    var buttons = Descendants(dialog).OfType<Button>().Where(b => b.IsVisible).ToList();
                    var body = string.Join(" ", Descendants(dialog).OfType<TextBlock>().Select(t => t.Text));
                    var retry = buttons.SingleOrDefault(b => Equals(b.Content, "仅重试设置"));
                    var keep = buttons.SingleOrDefault(b => Equals(b.Content, "保留当前设置"));
                    if (notices == 1)
                    {
                        Check("partial", dialog.Title.Contains("设置未恢复") && body.Contains("已保留当前设置")
                            && !body.Contains("覆盖完成") && Original());
                        Check("safe", keep is { IsEnabled: true } && ReferenceEquals(FocusManager.GetFocusedElement(dialog), keep));
                        keep?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else if (notices == 2)
                    {
                        Check("both", dialog.Title.Contains("设置") && body.Contains("合并导入") && Original());
                        if (retry is not { IsEnabled: true, ActualWidth: > 0, ActualHeight: > 0 }) return;
                        locked.Dispose();
                        laterId = shell.Store.Append("post-commit fixture", "probe", DateTimeOffset.UtcNow).Id;
                        retrying = true;
                        Dispatcher.BeginInvoke(Respond, DispatcherPriority.ContextIdle);
                        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    else if (notices == 3)
                    {
                        Check("imageNotice", retry is null && dialog.Title.Contains("部分原图未还原")
                            && body.Contains("合并导入") && !body.Contains("设置未恢复"));
                    }
                    else
                    {
                        Check("uncertain", retry is null && keep is null && dialog.Title.Contains("设置状态待确认")
                            && !body.Contains("已保留当前设置") && !body.Contains("fixture-diagnostic")
                            && shell.Settings.TargetLanguage == initial.TargetLanguage
                            && SettingsStore.ReadForStartup(AppPaths.SettingsFile).Store?.Current.TargetLanguage == initial.TargetLanguage);
                    }
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }
            Dispatcher.BeginInvoke(Respond, DispatcherPriority.ContextIdle);
            ui.ShowImportResult(owner, replace, true);
            Check("kept", notices == 1 && Original());
            // The second report also carries a simulated missing original.
            Dispatcher.BeginInvoke(Respond, DispatcherPriority.ContextIdle);
            ui.ShowImportResult(owner, replace with { ImagesNotRestored = 1 }, true);
            var current = SettingsStore.ReadForStartup(AppPaths.SettingsFile, requireExisting: true).Store?.Current;
            Check("retry", retrying && notices == 3 && changes == 1 && current?.TargetLanguage == "French"
                && shell.Settings.TargetLanguage == "French"
                && shell.Exclusions.Excludes(new("text", "fixture-restored", false)));
            Check("once", laterId > 0 && shell.Store.Count() == replace.Added + 1
                && shell.Store.Get(laterId)?.Text == "post-commit fixture");
            // An observer may fail on another setting after the first one
            // committed. The exception type alone is not proof of rollback.
            static void FailAfterSave(AppSettings _) =>
                throw new SettingsSaveException("fixture-diagnostic", new IOException());
            shell.SettingsStore.Changed += FailAfterSave;
            try
            {
                Dispatcher.BeginInvoke(Respond, DispatcherPriority.ContextIdle);
                ui.ShowImportResult(owner, replace with { SettingsJson = initial.ToBackupJson(false) }, true);
            }
            finally { shell.SettingsStore.Changed -= FailAfterSave; }
        }
        finally
        {
            shell.SettingsStore.Changed -= Changed;
            owner.Close();
        }
    }
}
#endif
