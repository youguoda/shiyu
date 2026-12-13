using System.ComponentModel;
using System.Windows;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class ExpressionEditorWindow : Window
{
    private readonly ExpressionBook _book;
    private readonly Entry _entry;
    private readonly ExpressionInfo _pair;
    private bool _removing;
    private bool _closing;
    internal bool HasUnsavedDraft => !_closing && (Original.Text != _pair.Original ||
        Translation.Text != _entry.Text || Term.IsChecked != _pair.IsTerm);
    internal ExpressionSave? Outcome { get; private set; }

    internal ExpressionEditorWindow(ExpressionBook book, Entry entry)
    {
        InitializeComponent();
        _book = book;
        _entry = entry;
        _pair = entry.Expression ?? throw new ArgumentException("请选择一条双语表达。", nameof(entry));
        Original.Text = _pair.Original;
        Translation.Text = entry.Text;
        Term.IsChecked = _pair.IsTerm;
        Original.TextChanged += Changed;
        Translation.TextChanged += Changed;
        Term.Click += Changed;
        Loaded += (_, _) => Translation.Focus();
    }

    private void Changed(object sender, RoutedEventArgs args)
    {
        _removing = false;
        Forget.Content = "移除配对…";
        Cancel.Content = HasUnsavedDraft ? "放弃修改" : "取消";
        Feedback.Text = "仅修改这条表达，不改原条目、翻译记录或剪贴板。";
    }

    private void OnCancel(object sender, RoutedEventArgs args)
    {
        _closing = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!HasUnsavedDraft) return;
        e.Cancel = true;
        Feedback.Text = "修改尚未保存，请保存或点「放弃修改」。";
    }

    private void OnSave(object sender, RoutedEventArgs args)
        => Commit(() => _book.Edit(_entry, Original.Text, Translation.Text, Term.IsChecked == true));

    private void OnForget(object sender, RoutedEventArgs args)
    {
        if (!_removing)
        {
            _removing = true;
            Forget.Content = "确认移除";
            Feedback.Text = "会移除保存的原文、术语标记和本次修改，保留原有译文与收藏状态。";
            return;
        }
        Commit(() => _book.Forget(_entry));
    }

    private void Commit(Func<ExpressionSave> write)
    {
        if (_closing) return;
        try
        {
            var result = write();
            if (result is not (ExpressionSave.Saved or ExpressionSave.Removed))
            {
                Feedback.Text = ExpressionUi.Feedback(result);
                return;
            }
            Outcome = result;
            _closing = true;
            Close();
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("expressionEdit", 1));
            Feedback.Text = "保存失败，请重试。";
        }
    }
}
