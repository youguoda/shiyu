#if DEBUG
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class SettingsWindow
{
    internal static async void ProbeServiceSpeed(AppShell shell)
    {
        var log = new StringBuilder();
        SettingsWindow? window = null;
        try
        {
            var settings = new AppSettings
            {
                TranslationBackend = TranslationBackendKind.OwnKey, BackendBaseUrl = "https://speed.invalid/v1",
                BackendModel = "fixture-chat", BackendPresetId = "",
            }.WithApiKey("synthetic");
            var store = new SettingsStore(settings);
            var count = shell.Store.Count();
            window = new SettingsWindow(store) { ShowActivated = false, ShowInTaskbar = false, Width = 660 };
            var row = window._presetRow!;
            using var server = new ServicePresetRow.SpeedFixture();
            row.ProbeInstallTransport(server);
            window.Show();
            window.JumpToItem("service.preset");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await row.ProbeSpeedFlow(log, server, window,
                () => window._textBoxes["service.model"].Text = "changed",
                () => window.OnSettingsChanged(settings with { TargetLanguage = "French" }),
                () => ReferenceEquals(settings, store.Current) && count == shell.Store.Count());
            var free = new AppSettings { TranslationBackend = TranslationBackendKind.Free };
            var freeStore = new SettingsStore(free);
            window = new SettingsWindow(freeStore) { ShowActivated = false, ShowInTaskbar = false, Width = 660 };
            window.Show();
            window.JumpToItem("service.free-status");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var status = Tree.FindDescendant<FreeEngineStatusRow>(window._rows["service.free-status"])
                ?? throw new InvalidOperationException("missing free status");
            await status.ProbeExpiry(log, window);
            log.AppendLine($"noRequest={server.Calls == 8 && ReferenceEquals(free, freeStore.Current) && count == shell.Store.Count()}");
        }
        catch (Exception failure)
        {
            // expected: only log a type, never the form or output.
            log.AppendLine($"error={failure.GetType().Name}");
        }
        finally
        {
            if (window is { IsVisible: true }) window.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "model-speed.log"), log.ToString());
        }
    }
}

internal sealed partial class FreeEngineStatusRow
{
    internal async Task ProbeExpiry(StringBuilder log, SettingsWindow window)
    {
        const string paused = "测试暂停";
        var live = string.Join("\n", FreeEngineStatus.Shared.Describe());
        log.AppendLine($"statusVisible={IsVisible && _watching && Text == live}");
        // The real row receives a short local deadline. No translation,
        // system clock change or writes to the shared health state.
        RenderStatus(([paused], TimeSpan.FromMilliseconds(45)));
        for (var i = 0; i < 50 && Text == paused; i++) await Task.Delay(20);
        log.AppendLine($"statusExpiry={Text == live && IsVisible && !_expiry.IsEnabled}");

        RenderStatus(([paused], TimeSpan.FromMilliseconds(80)));
        OnChanged(); // a refresh already queued when the user leaves
        window.JumpToPage("general");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(120);
        log.AppendLine($"statusHidden={!IsVisible && !_watching && !_expiry.IsEnabled && Text == paused}");
        window.JumpToItem("service.free-status");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        log.AppendLine($"statusReturn={IsVisible && _watching && Text == live}");

        RenderStatus(([paused], TimeSpan.FromMilliseconds(80)));
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        OnChanged();
        await Task.Delay(120);
        log.AppendLine($"statusClosed={!_watching && !_expiry.IsEnabled && Text == paused}");
    }
}

internal sealed partial class ServicePresetRow
{
    internal sealed class SpeedFixture : HttpMessageHandler
    {
        public int Calls;
        public int Clients;
        public bool OnlySample = true;
        public bool Reject;
        public bool IncludeUsage;
        public TaskCompletionSource? Gate;
        public CancellationToken LastToken;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellation))!;
            OnlySample &= request.RequestUri?.Host == "speed.invalid" && (bool)body["stream"]!
                && body["messages"]!.AsArray().Count == 2 && (string?)body["messages"]![1]!["content"] == ModelSpeedTest.Sample;
            LastToken = cancellation;
            var gate = Gate;
            Interlocked.Increment(ref Calls);
            if (gate is not null) await gate.Task; // Intentionally complete after cancellation.
            if (Reject) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            const string head = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"ignore\"}}]}\n\n";
            var text = gate is null ? "会议九点开始。" : "late";
            var usage = IncludeUsage ? "data: {\"usage\":{\"completion_tokens\":6}}\n\n" : "";
            var data = head + "data: {\"choices\":[{\"delta\":{\"content\":\"" + text + "\"}}]}\n\n" + usage + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(data, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    internal void ProbeInstallTransport(SpeedFixture handler)
    {
        CreateSpeedClient = () =>
        {
            handler.Clients++;
            return new HttpClient(handler, disposeHandler: false);
        };
    }

    internal async Task ProbeSpeedFlow(StringBuilder log, SpeedFixture server, SettingsWindow window,
        Action edit, Action unrelatedEdit, Func<bool> unchanged)
    {
        void Check(string key, bool value) => log.AppendLine($"{key}={value}");
        static void Click(Button button)
        {
            if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException();
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        async Task WaitFor(Func<bool> predicate)
        {
            for (var i = 0; i < 160 && !predicate(); i++) await Task.Delay(25);
            if (!predicate()) throw new TimeoutException();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        async Task Send()
        {
            var before = server.Calls;
            Click(_speed);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Click(_send);
            await WaitFor(() => Volatile.Read(ref server.Calls) > before);
        }

        Click(_speed);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var left = _send.TranslatePoint(default, window).X;
        Check("confirm", server.Calls == 0 && !_test.IsEnabled && _result.Text.Contains("speed.invalid")
            && _result.Text.Contains("fixture-chat") && _result.Text.Contains("计费")
            && _result.Text.Contains(ModelSpeedTest.Sample) && !_result.Text.Contains("synthetic")
            && _send.IsVisible && left > 0 && left + _send.ActualWidth < window.ActualWidth);
        Click(_speed);
        Check("dismiss", server.Calls == 0 && !_send.IsVisible && _test.IsEnabled);
        await Send();
        await WaitFor(() => _activeTest is null);
        Check("render", _result.Text.Contains("首包") && _result.Text.Contains("正文") && _result.Text.Contains("完成")
            && _result.Text.Contains("首次绘制") && !_result.Text.Contains("未采到") && _rendering is null
            && _piece.IsVisible && _piece.Text == "首段：会议九点开始。");
        Check("cold", _result.Text.Contains("首测 1 次，复测 0 次") && !_result.Text.Contains("token") && server.Calls == 1);
        server.IncludeUsage = true;
        await Send();
        await WaitFor(() => _activeTest is null);
        Check("repeat", _result.Text.Contains("首测 1 次，复测 1 次") && _result.Text.Contains("6 token")
            && server.Clients == 1 && server.Calls == 2);
        // Render the synthetic preset row only, after observing the real WPF
        // frame, so the off-screen render cannot satisfy the timing check.
        App.RenderToPng(Element, Path.Combine(DebugOverrides.ProbeDirectory!, "model-speed.png"));
        server.Reject = true;
        await Send();
        await WaitFor(() => _activeTest is null);
        Check("limited", _result.Text.Contains("频繁") && !_piece.IsVisible && _test.IsEnabled && server.Calls == 3);
        server.Reject = false;
        var old = server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Send();
        var stopped = server.LastToken;
        Click(_speed);
        Check("stop", stopped.IsCancellationRequested && _result.Text.Contains("已停止") && _test.IsEnabled);
        server.Gate = null;
        await Send();
        await WaitFor(() => _activeTest is null);
        old.TrySetResult();
        await Task.Delay(120);
        Check("late", _result.Text.Contains("首测 1 次，复测 2 次") && !_piece.Text.Contains("late")
            && server.Calls == 5 && server.OnlySample && unchanged());

        server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Send();
        unrelatedEdit();
        Check("unrelated", !server.LastToken.IsCancellationRequested && _activeTest is not null && _repeatSamples == 2);
        window.JumpToPage("general");
        await WaitFor(() => !Element.IsVisible);
        Check("page", server.LastToken.IsCancellationRequested && _speedClient is null && _activeTest is null);
        server.Gate.TrySetResult();
        window.JumpToItem("service.preset");
        await WaitFor(() => _speed.IsVisible);
        server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Send();
        edit();
        server.Gate.TrySetResult();
        await Task.Delay(100);
        Check("edit", server.LastToken.IsCancellationRequested && !_result.IsVisible && !_piece.IsVisible
            && _activeTest is null && _test.IsEnabled && _speedClient is null);
        server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Send();
        window.Close();
        server.Gate.TrySetResult();
        await Task.Delay(100);
        Check("close", server.LastToken.IsCancellationRequested && _activeTest is null && _rendering is null
            && _speedClient is null && server.Calls == 8 && server.OnlySample);
    }
}
#endif
