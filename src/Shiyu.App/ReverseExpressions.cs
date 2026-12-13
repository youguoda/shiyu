using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class ReverseInputWindow
{
    internal ExpressionBook? Expressions { get; init; }
    private CancellationTokenSource? _lookup;
    private bool _lookupComposing;
    private bool LookingUp => LookupHost.Visibility == Visibility.Visible;

    private void OnKeepExpression(object sender, RoutedEventArgs e)
    {
        if (_ending || LookingUp || Expressions is null || !KeepExpression.IsVisible || !KeepExpression.IsEnabled
            || _session.Template.Kind != PromptTemplateKind.Translate || _session.Composing || _session.WantCommit
            || _session.SettledOutput is not { Length: > 0 } output) return;
        ExpressionUi.Save(Expressions, _session.Text, output, null, KeepExpression, HintText);
        if (!KeepExpression.IsEnabled) KeepExpression.Content = "已保存";
    }

    private void OnLookup(object sender, RoutedEventArgs e)
    {
        if (Expressions is null || _ending || LookingUp || _session.Composing) return;
        Apply(_session.PauseForLookup());
        ComposeHost.Visibility = ResizeGrip.Visibility = Visibility.Collapsed;
        // Seed before TextChanged can schedule a second lookup.
        LookupQuery.Text = _session.Text;
        LookupHost.Visibility = Visibility.Visible;
        FitHeightCap();
        LookupQuery.Focus();
        LookupQuery.SelectAll();
        RequestLookup();
    }

    private void OnBackToInput(object sender, RoutedEventArgs e) => LeaveLookup();

    private void LeaveLookup()
    {
        if (!LookingUp) return;
        LookupHost.Visibility = Visibility.Collapsed;
        CancelLookup();
        _lookupComposing = false;
        LookupQuery.Clear();
        LookupStatus.Text = "";
        ComposeHost.Visibility = ResizeGrip.Visibility = Visibility.Visible;
        FitHeightCap();
        if (!_ending) InputBox.Focus();
    }

    private void OnLookupChanged(object sender, TextChangedEventArgs e)
    {
        if (LookingUp) RequestLookup();
    }

    private void CancelLookup()
    {
        var previous = _lookup;
        _lookup = null;
        previous?.Cancel();
        LookupRows.ItemsSource = null;
        CopySource.IsEnabled = CopyExpression.IsEnabled = false;
    }

    private async void RequestLookup()
    {
        CancelLookup();
        if (_ending || !LookingUp || Expressions is not { } book) return;
        if (_lookupComposing)
        {
            LookupStatus.Text = "正在输入…";
            return;
        }

        var query = LookupQuery.Text;
        using var request = _lookup = new CancellationTokenSource();
        var token = request.Token;
        LookupStatus.Text = "正在本地查找…";
        try
        {
            if (query.Length > 0) await Task.Delay(100, token);
            var rows = await Task.Run(() =>
            {
                var matches = book.Lookup(query, cancellation: token);
                var terms = book.TermsIn(query, cancellation: token);
                return matches.Concat(terms).DistinctBy(entry => entry.Id).ToArray();
            }, token);
            if (_lookup != request || _ending || !LookingUp || query != LookupQuery.Text) return;
            _lookup = null;
            LookupRows.ItemsSource = rows;
            if (rows.Length > 0)
            {
                LookupRows.SelectedIndex = 0;
                LookupRows.ScrollIntoView(rows[0]);
            }
            LookupStatus.Text = rows.Length > 0 ? "Enter 复制译文" : "没有匹配，可先收藏表达";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // expected: typing, closing or returning to the draft superseded the query.
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("lookup", 1));
            if (_lookup == request) LookupStatus.Text = "查找失败，请重试";
        }
        finally
        {
            if (_lookup == request) _lookup = null;
        }
    }

    private void OnLookupSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!LookingUp || _lookup is not null) return;
        CopySource.IsEnabled = CopyExpression.IsEnabled = LookupRows.SelectedItem is Entry;
    }

    private void OnCopyExpression(object sender, RoutedEventArgs e) => CopyLocal(original: false);
    private void OnCopySource(object sender, RoutedEventArgs e) => CopyLocal(original: true);

    private void CopyLocal(bool original)
    {
        if (!LookingUp || _ending || _lookup is not null || _lookupComposing
            || LookupRows.SelectedItem is not Entry { Expression: { } pair } row) return;
        try
        {
            if (Expressions?.CanUse(row) != true)
            {
                CancelLookup();
                LookupStatus.Text = "表达已变化，请重新查找";
                return;
            }
            LookupStatus.Text = _paste.Leave(original ? pair.Original : row.Text)
                ? original ? "已复制原文" : "已复制译文"
                : "复制失败，请重试";
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("copyExpression", 1));
            LookupStatus.Text = "复制失败，请重试";
        }
    }

    private void LookupKey(KeyEventArgs e, ModifierKeys modifiers)
    {
        if (_lookupComposing) return;
        if (e.Key == Key.Escape || e.Key == Key.F && modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!e.IsRepeat) LeaveLookup();
        }
        else if (e.Key == Key.Enter)
        {
            // Only a single plain Enter activates the selected row or button.
            if (e.IsRepeat || modifiers != ModifierKeys.None) e.Handled = true;
            else if (e.OriginalSource is not ButtonBase)
            {
                e.Handled = true;
                CopyLocal(original: false);
            }
        }
        else if (e.Key is Key.Up or Key.Down && LookupRows.Items.Count > 0)
        {
            e.Handled = true;
            LookupRows.SelectedIndex = Math.Clamp(LookupRows.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, LookupRows.Items.Count - 1);
            LookupRows.ScrollIntoView(LookupRows.SelectedItem);
        }
    }

    private void SetLookupComposition(bool composing)
    {
        if (!LookingUp || _lookupComposing == composing) return;
        _lookupComposing = composing;
        RequestLookup();
    }
}
