using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>只有明确点「编辑与解释」才打开可激活的窗口；默认阅读、复制和贴回的对象保持不变。</summary>
internal partial class ResultEditorWindow : Window
{
    internal sealed record Actions(
        Func<string, bool> Copy,
        Func<ExclusionPolicy> Exclusions,
        Func<AppSettings?> Settings,
        Func<AppSettings, IStreamingModel> Model,
        Action Configure);

    private sealed record Target(string Url, string Model)
    {
        public string Label => $"{KeyOrigin.Of(Url)} · {Model}";
        public static Target? From(AppSettings? settings) => settings is { Backend.IsConfigured: true }
            && KeyOrigin.IsServiceAddress(settings.BackendBaseUrl)
            ? new(settings.BackendBaseUrl.TrimEnd('/'), settings.BackendModel) : null;
    }

    private readonly Actions _actions;
    private readonly IReadOnlyList<string?> _sourceApps;
    private readonly ResultTrail _trail;
    private Target? _destination;
    private (Target Target, ResultDraft Page)? _pendingDestination;
    private bool _discardConfirmed;
    private bool _restoring;
    private CancellationTokenSource? _running;
    private bool _closed;

    internal ResultEditorWindow(string text, IReadOnlyList<string?> sourceApps, Actions actions)
    {
        InitializeComponent();
        _actions = actions;
        _sourceApps = sourceApps;
        Editor.Text = text;
        _trail = new ResultTrail(Editor.Text);
        InputProps.SetPlaceholder(Editor, "粘贴或输入内容，可编辑后选择其中一段进行解释");
        Editor.SelectionChanged += (_, _) => Refresh();
        Editor.TextChanged += (_, _) =>
        {
            if (_running is null && !_restoring)
            {
                _trail.Capture(Snapshot());
                CloseChoice.Visibility = Visibility.Collapsed;
            }
            Refresh();
        };
        Loaded += (_, _) => Editor.Focus();
        Activated += (_, _) =>
        {
            // 编辑时盖过常驻的来源窗口；切去其他应用或模型设置时不留在最前。
            Topmost = true;
            Refresh();
        };
        Deactivated += (_, _) => Topmost = false;
        Closed += (_, _) =>
        {
            _closed = true;
            _running?.Cancel();
        };
        CommandManager.AddPreviewExecutedHandler(Editor, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Copy && Editor.SelectionLength > 0)
            {
                e.Handled = true;
                CopyTarget();
            }
        });
        Status.Text = "Ctrl+Enter 解释 · 不自动保存";
        Refresh();
    }

    private ResultDraft Snapshot() => new(Editor.Text, Editor.SelectionStart, Editor.SelectionLength);

    internal bool HasUnsavedDraft => _trail.HasChanges;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!HasUnsavedDraft || _discardConfirmed || e.Cancel) return;
        e.Cancel = true;
        StopIfRunning();
        var count = Enumerable.Range(0, _trail.Count).Count(_trail.Changed);
        CloseQuestion.Text = $"有 {count} 页修改未保存";
        CloseChoice.Visibility = Visibility.Visible;
        KeepEditing.Focus();
    }

    private void OnDiscard(object sender, RoutedEventArgs e)
    {
        _discardConfirmed = true;
        Close();
    }

    private void OnKeepEditing(object sender, RoutedEventArgs e)
    {
        CloseChoice.Visibility = Visibility.Collapsed;
        Editor.Focus();
    }

    private void Refresh()
    {
        var busy = _running is not null;
        var selection = Editor.SelectionLength > 0;
        var model = busy ? _destination : Target.From(_actions.Settings());
        _destination ??= model;
        if (_pendingDestination is { } pending && (model != pending.Target || Snapshot() != pending.Page))
        {
            _pendingDestination = null;
            Status.Text = "目标或选区已变化，未发送";
        }
        Heading.Text = busy ? "正在解释" : _trail.Label(_trail.Current);
        Previous.Visibility = _trail.Parent < 0 ? Visibility.Collapsed : Visibility.Visible;
        Previous.IsEnabled = !busy;
        Pages.Visibility = _trail.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Pages.IsEnabled = !busy;
        Pages.Content = $"本次记录 · {_trail.Count}";
        Configure.Visibility = model is null && !busy ? Visibility.Visible : Visibility.Collapsed;
        Destination.Text = model is null
            ? "解释需要自备模型，编辑和复制可离线使用"
            : $"{(model == _destination ? "解释模型" : "新目标")}：{model.Label}";
        Copy.Content = selection ? "复制选中" : "复制全文";
        Copy.IsEnabled = Editor.Text.Length > 0;
        Explain.Content = busy ? "停止" : _pendingDestination.HasValue ? "确认发送" : selection ? "解释选中" : "解释全文";
        Explain.ToolTip = busy ? "停止解释，保留收到的文字（Esc）"
            : model is null ? "先配置自备模型，仍可在本地编辑和复制"
            : _pendingDestination.HasValue ? $"确认发送到 {model.Label}（Esc 取消）"
            : "仅解释选中文字；没有选区时解释当前页全文（Ctrl+Enter）";
        Explain.IsEnabled = busy || (model is not null && !string.IsNullOrWhiteSpace(
            selection ? Editor.SelectedText : Editor.Text));
    }

    private void OnConfigure(object sender, RoutedEventArgs e) => _actions.Configure();

    private void OnCopy(object sender, RoutedEventArgs e) => CopyTarget();

    private void CopyTarget()
    {
        var target = Snapshot().Target;
        if (target.Length > 0)
        {
            Status.Text = _actions.Copy(target) ? "已复制" : "复制失败，请稍后重试";
        }
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => Navigate(_trail.Parent);

    private void OnShowPages(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Pages, Placement = PlacementMode.Bottom };
        for (var i = 0; i < _trail.Count; i++)
        {
            var index = i;
            var item = new MenuItem { Header = _trail.Label(index), IsChecked = index == _trail.Current };
            item.Click += (_, _) => Navigate(index);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void Navigate(int index)
    {
        if (_running is not null || index < 0 || index == _trail.Current) return;
        _trail.Capture(Snapshot(), Editor.VerticalOffset);
        _trail.Navigate(index);
        RestoreCurrentPage();
        Status.Text = "已恢复文字与选区";
    }

    private void RestoreCurrentPage()
    {
        var page = _trail.Draft;
        _restoring = true;
        CloseChoice.Visibility = Visibility.Collapsed;
        Editor.IsUndoEnabled = false;
        Editor.Text = page.Text;
        Editor.IsUndoEnabled = true;
        Editor.Select(page.SelectionStart, page.SelectionLength);
        _restoring = false;
        Editor.Focus();
        Editor.ScrollToVerticalOffset(_trail.VerticalOffset);
        Refresh();
    }

    private async void OnEditorKey(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key == Key.ImeProcessed || InputManager.Current.IsInMenuMode) return;
        if (CloseChoice.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                OnKeepEditing(this, e);
            }
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!e.IsRepeat && _running is null && Explain.IsEnabled)
            {
                await ExplainAsync();
            }
        }
        else if (e.Key == Key.System && e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            Navigate(_trail.Parent);
        }
        else if (e.Key == Key.Escape && _running is not null)
        {
            e.Handled = true;
            Stop();
        }
        else if (e.Key == Key.Escape && _pendingDestination.HasValue)
        {
            e.Handled = true;
            _pendingDestination = null;
            Refresh();
            Status.Text = "已取消，未发送";
        }
    }

    private async void OnExplain(object sender, RoutedEventArgs e)
    {
        if (_running is not null)
        {
            Stop();
            return;
        }

        await ExplainAsync();
    }

    private void Stop()
    {
        _running?.Cancel();
        Finish("已停止", incomplete: true);
    }

    internal void StopIfRunning()
    {
        if (_running is not null) Stop();
    }

    private void Finish(string message, bool incomplete = false)
    {
        _running = null;
        Editor.IsReadOnly = false;
        Editor.IsUndoEnabled = true;
        if (string.IsNullOrWhiteSpace(Editor.Text))
        {
            RestoreCurrentPage();
        }
        else
        {
            _trail.AddAnswer(Editor.Text, incomplete);
        }

        Status.Text = message;
        Refresh();
    }

    private async Task ExplainAsync()
    {
        if (_running is not null || _closed || CloseChoice.IsVisible) return;
        var settings = _actions.Settings();
        if (settings is null || Target.From(settings) is not { } target)
        {
            Refresh();
            return;
        }

        var page = Snapshot();
        var request = page.ExplanationFor(_actions.Exclusions(), _sourceApps);
        if (request is null)
        {
            _pendingDestination = null;
            Refresh();
            Status.Text = "内容为空或命中排除规则，未发送";
            return;
        }

        if (target != _destination && _pendingDestination != (target, page))
        {
            _pendingDestination = (target, page);
            Refresh();
            Status.Text = $"目标已变化，确认后发送{(page.SelectionLength > 0 ? "选中内容" : "全文")} · Esc 取消";
            return;
        }
        _destination = target;
        _pendingDestination = null;
        using var run = new CancellationTokenSource();
        _running = run;
        _trail.Capture(page, Editor.VerticalOffset);
        Editor.IsReadOnly = true;
        Editor.IsUndoEnabled = false;
        Editor.Text = string.Empty;
        Status.Text = "等待解释…";
        Refresh();

        try
        {
            var model = _actions.Model(settings);
            await Task.Run(async () =>
            {
                // 不复用翻译的回声换向和清洗逻辑。按节拍追加，避免每个 token 重建整段文本。
                var buffer = new StringBuilder();
                var clock = Stopwatch.StartNew();
                async Task Flush()
                {
                    if (buffer.Length == 0) return;
                    var chunk = buffer.ToString();
                    buffer.Clear();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_closed || _running != run) return;
                        Editor.AppendText(chunk);
                        Status.Text = "正在解释…";
                    }, DispatcherPriority.Background, run.Token);
                    clock.Restart();
                }

                var first = true;
                await foreach (var piece in model.StreamAsync(request, run.Token))
                {
                    run.Token.ThrowIfCancellationRequested();
                    if (piece.Length == 0) continue;
                    buffer.Append(piece);
                    if (first || clock.Elapsed >= RenderCadence.Default)
                    {
                        first = false;
                        await Flush();
                    }
                }
                await Flush();
            }, run.Token);

            if (!_closed && _running == run)
            {
                Finish(string.IsNullOrWhiteSpace(Editor.Text) ? "没有收到解释，已返回" : "可编辑或选词继续解释");
            }
        }
        catch (Exception failure) when (run.IsCancellationRequested
            && failure is OperationCanceledException or System.IO.IOException or System.Net.Http.HttpRequestException or TranslationFailedException)
        {
            // expected: 停止或关窗也可能关闭底层读流，不覆盖新一轮或记录为故障。
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.AgentActionFailed, failure);
            if (!_closed && _running == run)
            {
                var error = TranslationUserErrorMapper.Describe(failure, failure.Message);
                Finish(error.Kind == TranslationErrorKind.Other ? "解释失败，请重试" : error.Title, incomplete: true);
            }
        }
    }
}
