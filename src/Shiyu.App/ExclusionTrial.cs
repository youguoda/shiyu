using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>Read-only trial: no settings editor, clipboard, history or model port.</summary>
internal sealed class ExclusionTrial : StackPanel
{
    private readonly Func<ExclusionPolicy> _current;
    private readonly TextBox _app = Input("TrialApp", "来源应用名（可选）", "来源应用名，例如 notepad");
    private readonly TextBox _sample = Input("TrialText", "示例文字", "输入示例文字，不要使用真实敏感信息");
    private readonly Button _run = Action("TrialCheck", "检查样例");
    private readonly TextBlock _result = new() { TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? _active;

    public ToggleButton Toggle { get; } = new()
    {
        Content = "试算排除规则",
        Padding = new Thickness(10, 3, 10, 3),
        Margin = new Thickness(0, 12, 0, 0),
        Cursor = Cursors.Hand,
    };

    public ExclusionTrial(Func<ExclusionPolicy> current)
    {
        _current = current;
        Visibility = Visibility.Collapsed;
        Margin = new Thickness(0, 10, 0, 0);
        Toggle.SetResourceReference(StyleProperty, "SegmentChip");
        AutomationProperties.SetAutomationId(Toggle, "ExclusionTrial");
        Toggle.Checked += (_, _) =>
        {
            Visibility = Visibility.Visible;
            _app.Focus();
        };
        Toggle.Unchecked += (_, _) =>
        {
            ClearSample();
            Visibility = Visibility.Collapsed;
        };
        Unloaded += (_, _) => Toggle.IsChecked = false;

        var note = new TextBlock
        {
            Text = "只在本机试算当前生效的规则。样例不会保存或发送，收起或切换页面后清空。",
            TextWrapping = TextWrapping.Wrap,
        };
        note.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        note.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        Children.Add(note);
        Children.Add(_app);
        _sample.AcceptsReturn = true;
        _sample.TextWrapping = TextWrapping.Wrap;
        _sample.VerticalContentAlignment = VerticalAlignment.Top;
        _sample.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _sample.Height = 74;
        Children.Add(_sample);
        _app.TextChanged += (_, _) => InvalidateResult();
        _sample.TextChanged += (_, _) => InvalidateResult();

        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        _run.IsEnabled = false;
        _run.Click += CheckSample;
        var clear = Action("TrialClear", "清空样例");
        clear.Click += (_, _) => { ClearSample(); _app.Focus(); };
        actions.Children.Add(_run);
        actions.Children.Add(clear);
        Children.Add(actions);
        _result.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetAutomationId(_result, "TrialResult");
        AutomationProperties.SetLiveSetting(_result, AutomationLiveSetting.Polite);
        Children.Add(_result);
    }

    private static TextBox Input(string id, string name, string placeholder)
    {
        var box = new TextBox { IsUndoEnabled = false, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(8, 5, 8, 5) };
        box.SetResourceReference(Control.BackgroundProperty, "Brush.SurfaceInput");
        InputProps.SetPlaceholder(box, placeholder);
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, name);
        return box;
    }

    private static Button Action(string id, string text)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, text);
        return button;
    }

    private void ClearSample()
    {
        _app.Clear();
        _sample.Clear();
        InvalidateResult();
    }

    public void InvalidateResult()
    {
        var old = _active;
        _active = null;
        old?.Cancel();
        _result.Text = "";
        _run.IsEnabled = !string.IsNullOrWhiteSpace(_app.Text) || _sample.Text.Length != 0;
    }

    private async void CheckSample(object sender, RoutedEventArgs e)
    {
        if (!_run.IsEnabled || !IsVisible) return;
        var policy = _current();
        var sample = new ClipboardSnapshot(_sample.Text, _app.Text.Trim(), false);
        using var operation = _active = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _run.IsEnabled = false;
        _result.Text = "正在检查…";
        try
        {
            var verdict = await Task.Run(() => policy.Check(sample, operation.Token), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(_active, operation)) _result.Text = Describe(verdict);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_active, operation)) _result.Text = "试算超时，未得出结论。请简化规则后重试。";
        }
        catch (Exception)
        {
            // expected: never put regex input, the sample or exception text in a log.
            if (ReferenceEquals(_active, operation)) _result.Text = "无法完成试算，请检查规则。";
        }
        finally
        {
            if (ReferenceEquals(_active, operation))
            {
                _active = null;
                _run.IsEnabled = true;
            }
        }
    }

    private static string Describe(ExclusionCheck check)
    {
        var text = check.Match switch
        {
            ExclusionMatch.BuiltInApp => "会排除：命中内置应用名单。",
            ExclusionMatch.SourceApp => "会排除：命中「我的排除」中的应用。",
            ExclusionMatch.ContentPattern => $"会排除：命中第 {check.PatternNumber} 条内容正则。",
            ExclusionMatch.Marker => "会排除：应用要求不记录。",
            _ => "未命中排除规则。实际记录还取决于暂停状态和应用的隐私标记。",
        };
        if (check.InvalidPatterns > 0) text += $" 已跳过 {check.InvalidPatterns} 条无效正则。";
        if (check.TimedOutPatterns > 0) text += $" 有 {check.TimedOutPatterns} 条正则执行超时。";
        return text;
    }
}
