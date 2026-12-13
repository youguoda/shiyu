using System.IO;
using System.Windows;
using System.Windows.Controls;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 导出的那一趟（评审 2026-10-16 F-19）：有选中就先问导出选中的还是全部，再选文件与格式（CSV / Markdown），
/// 在后台写完，说一句结果。剪贴板历史与翻译记录共用。
/// </summary>
internal static class ExportUi
{
    /// <param name="what">「剪贴板历史」或「翻译记录」：对话框标题与默认文件名用。</param>
    /// <param name="selectedCount">选中了几条；0 就不问，直接导出全部。</param>
    /// <param name="selection">选中的那些（列表顺序），在后台线程上取——全选上万条也不卡界面。</param>
    /// <param name="everything">全部，在后台线程上一页一页地读。</param>
    /// <param name="write">写进去，返回写了几条。</param>
    /// <param name="tell">结果的一句话，在界面线程上说。</param>
    public static async void Run<T>(
        Window owner,
        string what,
        int selectedCount,
        Func<IEnumerable<T>> selection,
        Func<IEnumerable<T>> everything,
        Func<TextWriter, IEnumerable<T>, ExportFormat, int> write,
        Action<string> tell)
    {
        // async void 逃出去的异常是进程级崩溃（O-05）：写文件的失败收成一句人话与一行日志。
        try
        {
            var onlySelected = false;
            if (selectedCount > 0)
            {
                var answer = ContentDialog.Show(
                    owner,
                    $"导出{what}",
                    $"导出选中的 {selectedCount} 条，还是全部？",
                    new ContentDialogButton("取消", ContentDialogButtonStyle.Standard, IsCancelFocus: true),
                    new ContentDialogButton($"选中的 {selectedCount} 条"),
                    new ContentDialogButton("全部"));
                if (answer is not (1 or 2))
                {
                    return;
                }

                onlySelected = answer == 1;
            }

            var source = onlySelected ? selection : everything;
            await SaveAsync(owner, what, (writer, format) => write(writer, source(), format), tell);
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.BackupOperationFailed, failure, ("export", 1));
            tell(FailureMessage(failure));
        }
    }

    internal static LogExportScope? ChooseLogScope(Window owner, LogExportPlan plan)
    {
        if (plan.AllCount == 0 || plan.FilteredCount == 0) return null;
        var body = new StackPanel();
        var what = plan.VocabularyOnly ? "生词本" : "翻译记录";
        void Add(LogExportScope scope, string label)
        {
            var option = new RadioButton
            {
                Content = label, Tag = scope, IsChecked = body.Children.Count == 0,
                Margin = new Thickness(0, 4, 0, 8), VerticalContentAlignment = VerticalAlignment.Center,
            };
            option.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
            body.Children.Add(option);
        }
        if (plan.SelectedCount > 0) Add(LogExportScope.Selected, $"仅选中的 {plan.SelectedCount} 条记录");
        if (plan.FilteredCount is { } matches) Add(LogExportScope.Filtered, $"匹配搜索的全部 {matches} 条记录");
        var all = plan.VocabularyOnly ? "整个生词本" : "全部翻译记录";
        Add(LogExportScope.All, $"{all}（{plan.AllCount} 条记录{(plan.FilteredCount is null ? "" : "，忽略搜索")}）");
        if (plan.VocabularyOnly)
        {
            var note = new TextBlock { Text = "相同词头仅保留所选范围内最新的一条。CSV 可导入 Anki。" };
            note.SetResourceReference(FrameworkElement.StyleProperty, "ContentDialogBody");
            body.Children.Add(note);
        }
        var answer = ContentDialog.Show(owner, $"导出{what}", body,
            new ContentDialogButton("取消", IsCancelFocus: true), new ContentDialogButton("选择文件…"));
        return answer == 1 && body.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag
            is LogExportScope scope ? scope : null;
    }

    internal static async Task SaveAsync(Window owner, string what, Func<TextWriter, ExportFormat, int> write,
        Action<string> tell, string unit = "条")
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"导出{what}",
            Filter = ExportFile.Filter,
            FileName = ExportFile.DefaultName(what, DateTime.Now),
        };
        if (dialog.ShowDialog(owner) != true) return;

        var path = dialog.FileName;
        var format = ExportFile.FormatAt(dialog.FilterIndex);
        var written = await Task.Run(() => WriteFile(path, format, write));
        tell($"已导出 {written} {unit}到 {Path.GetFileName(path)}。");
    }

    internal static string FailureMessage(Exception failure)
        => failure is IOException or UnauthorizedAccessException
            ? "导出没能完成：写不进那个位置，换个文件夹再试。"
            : "导出没能完成，详情在日志里。";

    /// <summary>先写到旁边、写完再换上：中途出错不留半个文件，也不毁掉同名的旧文件。</summary>
    internal static int WriteFile(string path, ExportFormat format, Func<TextWriter, ExportFormat, int> write)
    {
        var staging = path + ".partial";
        try
        {
            int count;
            using (var writer = new StreamWriter(staging, append: false, ExportFile.EncodingFor(format)))
            {
                count = write(writer, format);
            }

            File.Move(staging, path, overwrite: true);
            return count;
        }
        catch
        {
            try
            {
                File.Delete(staging);
            }
            catch (IOException)
            {
                // expected: 删不掉的半截文件留着，不掩盖真正的失败——下面原样抛出去。
            }

            throw;
        }
    }
}
