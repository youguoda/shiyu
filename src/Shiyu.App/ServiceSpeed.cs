using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiyu.Core;

namespace Shiyu.App;

internal sealed partial class ServicePresetRow
{
    private const string SpeedLabel = "流式测速…";
    private readonly Button _speed = new()
    {
        Content = SpeedLabel, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3),
        Cursor = Cursors.Hand, ToolTip = "确认后只发一条固定样例，测量实际流式翻译，可能产生费用",
    };
    private readonly Button _send = new()
    {
        Content = "发送一次", Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(10, 3, 10, 3),
        HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Cursor = Cursors.Hand,
    };
    private readonly TextBlock _piece = new()
    {
        Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0),
        MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    // This pool exists only while the user measures the same target in this
    // view. "Repeat" does not imply a warm model or even the same TCP socket.
    private Func<HttpClient> CreateSpeedClient { get; set; } = () => new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });
    private HttpClient? _speedClient;
    private CancellationTokenSource? _activeTest;
    private (string Url, string Model, string Preset)? _confirmTarget;
    private int _initialSamples;
    private int _repeatSamples;
    private EventHandler? _rendering;

    private void BuildSpeedTest(Panel actions, Panel panel)
    {
        actions.Children.Add(_speed);
        panel.Children.Add(_send);
        panel.Children.Add(_piece);
        _speed.Click += (_, _) => ChooseSpeedTest();
        _send.Click += async (_, _) => await RunSpeedTestAsync();
        _piece.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_result, System.Windows.Automation.AutomationLiveSetting.Polite);
    }

    private void ClearFirstPiece()
    {
        StopWatchingFrame();
        _piece.Visibility = Visibility.Collapsed;
        _piece.Text = "";
    }

    private void FinishTest()
    {
        StopWatchingFrame();
        _activeTest = null;
        _confirmTarget = null;
        _speed.Content = SpeedLabel;
        _send.Visibility = Visibility.Collapsed;
        _speed.IsEnabled = _test.IsEnabled = true;
    }

    private void ResetTests()
    {
        var previous = _activeTest;
        FinishTest();
        ClearFirstPiece();
        _result.Text = "";
        _result.Visibility = Visibility.Collapsed;
        previous?.Cancel();
        _speedClient?.Dispose();
        _speedClient = null;
        _initialSamples = _repeatSamples = 0;
    }

    private void ChooseSpeedTest()
    {
        ClearFirstPiece();
        if (_activeTest is { } running)
        {
            FinishTest();
            running.Cancel();
            ShowResult("已停止测速。已发出的请求仍可能计费。", "Brush.TextSecondary");
            return;
        }
        if (_confirmTarget.HasValue)
        {
            FinishTest();
            ShowResult("已取消，未发送。", "Brush.TextSecondary");
            return;
        }

        var form = _readForm();
        if (ModelSpeedTest.Validate(form) is { } error)
        {
            ShowResult(error, "Brush.TextSecondary");
            return;
        }
        var options = form.Options;
        _confirmTarget = (options.BaseUrl, options.Model, _state.Text);
        _test.IsEnabled = false;
        _speed.Content = "取消";
        var origin = KeyOrigin.Of(options.BaseUrl);
        ShowResult($"将向 {origin} 的 {options.Model} 发送一次翻译请求，可能计费。\n"
            + $"固定样例：{ModelSpeedTest.Sample}\n不发送剪贴板或历史，不自动重试。", "Brush.TextSecondary");
        _send.Visibility = Visibility.Visible;
        _send.BringIntoView();
    }

    private async Task RunSpeedTestAsync()
    {
        if (_activeTest is not null || _confirmTarget is not { } confirmed || !_send.IsVisible) return;
        var form = _readForm();
        if (ModelSpeedTest.Validate(form) is not null
            || confirmed != (form.Options.BaseUrl, form.Options.Model, _state.Text))
        {
            ResetTests();
            ShowResult("配置已变化，请重新确认测速目标。", "Brush.TextSecondary");
            return;
        }

        _confirmTarget = null;
        _send.Visibility = Visibility.Collapsed;
        _speed.Content = "停止测速";
        if (Element.IsKeyboardFocusWithin) _speed.Focus();
        using var request = _activeTest = new CancellationTokenSource();
        var token = request.Token;
        var run = new ModelSpeedTest();
        var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preset = ProviderPresets.Find(confirmed.Preset);
        var initial = _speedClient is null;
        var kind = initial ? "首测" : "复测";
        ShowResult($"{kind} · 等待首包…", "Brush.TextSecondary");
        try
        {
            var http = _speedClient ??= CreateSpeedClient();
            // The reader never waits for layout. An entire short answer may
            // arrive before WPF has drawn its first word.
            void Post(Action update) => _result.Dispatcher.InvokeAsync(() =>
            {
                if (_activeTest == request) update();
            }, System.Windows.Threading.DispatcherPriority.Normal, token);

            void OnFirstText(string text) => Post(() =>
            {
                ShowResult($"{kind} · 已收到正文，等待结束…", "Brush.TextSecondary");
                WatchFirstFrame(didDraw =>
                {
                    if (didDraw) run.MarkRendered();
                    drawn.TrySetResult();
                });
                text = text.Trim();
                var length = Math.Min(48, text.Length);
                if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
                _piece.Text = "首段：" + text[..length] + (length < text.Length ? "…" : "");
                _piece.Visibility = Visibility.Visible;
            });
            void OnFirstPacket() => Post(() => ShowResult($"{kind} · 已收到首包，等待正文…", "Brush.TextSecondary"));
            var result = await Task.Run(() => run.RunAsync(form, preset, http, OnFirstText, token, OnFirstPacket), token);
            if (_activeTest != request) return;
            static string Ms(TimeSpan? t) => t is { } value ? $"{value.TotalMilliseconds:F0} ms" : "未采到";
            if (result.Error is { } failure)
            {
                ClearFirstPiece();
                var partial = result.FirstPacket is null ? "" : $"\n首包 {Ms(result.FirstPacket)}，正文 {Ms(result.FirstText)}";
                ShowResult($"{kind}：{failure}{partial}", "Brush.Danger");
                return;
            }

            await Task.WhenAny(drawn.Task, Task.Delay(1000, token));
            if (_activeTest != request) return;
            StopWatchingFrame();
            if (initial) _initialSamples++;
            else _repeatSamples++;
            var usage = result.CompletionTokens is { } tokens ? $"\n服务报告输出 {tokens} token" : "";
            ShowResult($"{kind} · 首包 {Ms(result.FirstPacket)}，正文 {Ms(result.FirstText)}\n"
                + $"首次绘制 {Ms(run.Rendered)}，完成 {Ms(result.Completed)}\n"
                + $"成功样本：首测 {_initialSamples} 次，复测 {_repeatSamples} 次{usage}", "Brush.Accent");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // expected: 停止、编辑表单、切页或关窗后，原请求不再拥有结果行。
        }
        catch (Exception failure)
        {
            if (_activeTest != request) return;
            Log.Event(LogEvent.TranslationFailed, failure, ("speed", 1));
            ClearFirstPiece();
            ShowResult("测速未完成，请检查配置与网络后再试。", "Brush.Danger");
        }
        finally
        {
            if (_activeTest == request) FinishTest();
        }
    }

    private void WatchFirstFrame(Action<bool> drawn)
    {
        StopWatchingFrame();
        var started = Environment.TickCount64;
        _rendering = (_, _) =>
        {
            var ready = _piece.IsVisible && _piece.ActualWidth > 0 && _piece.ActualHeight > 0
                && Window.GetWindow(_piece) is { IsVisible: true, WindowState: not WindowState.Minimized }
                && VisualTreeHelper.GetDrawing(_piece) is { Children.Count: > 0 } && InsideScrollArea();
            if (!ready && Environment.TickCount64 - started < 1000) return;
            StopWatchingFrame();
            drawn(ready);
        };
        CompositionTarget.Rendering += _rendering;
    }

    private bool InsideScrollArea()
    {
        for (var parent = VisualTreeHelper.GetParent(_piece); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer scroll) continue;
            var at = _piece.TranslatePoint(new Point(0, _piece.ActualHeight / 2), scroll);
            if (at.Y < 0 || at.Y >= scroll.ActualHeight || at.X >= scroll.ActualWidth || at.X + _piece.ActualWidth <= 0)
                return false;
        }
        return true;
    }

    private void StopWatchingFrame()
    {
        if (_rendering is null) return;
        CompositionTarget.Rendering -= _rendering;
        _rendering = null;
    }
}
