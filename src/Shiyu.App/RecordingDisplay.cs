using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>One deadline and one UI timer, even with several windows open.
/// A timer is only a reminder: always recheck wall time after sleep or a clock change.</summary>
internal sealed class RecordingDisplay : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly DispatcherTimer _alarm = new();
    private bool _disposed;

    internal RecordingPause Pause { get; } = new();
    internal event Action<PausedRecording?>? Updated;
    internal event Action? AutoResumed;

    internal RecordingDisplay(TimeProvider clock)
    {
        _clock = clock;
        Pause.Changed += Refresh;
        _alarm.Tick += OnAlarm;
    }

    internal void OnMessage(WindowMessage message)
    {
        if (message.ClockOrResume && Pause.Until is not null) Refresh();
    }

    private void OnAlarm(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_disposed) return;
        if (!_alarm.Dispatcher.CheckAccess())
        {
            _alarm.Dispatcher.InvokeAsync(Refresh);
            return;
        }

        _alarm.Stop();
        var now = _clock.GetLocalNow();
        if (Pause.ResumeIfDue(now))
        {
            // ResumeIfDue raised Changed synchronously, including the active-state update.
            AutoResumed?.Invoke();
            return;
        }
        var state = Pause.Status(now);
        if (state?.Remaining is { } delay)
        {
            _alarm.Interval = TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, int.MaxValue));
            _alarm.Start();
        }
        Updated?.Invoke(state);
    }

    /// <summary>Only change the status line and any empty-state copy, never the current selection or undo.</summary>
    internal void Bind(Window owner, TextBlock line, Action? updateEmpty = null, string? activeLabel = null)
    {
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        void Render(PausedRecording? state)
        {
            var paused = state is not null;
            line.Text = state is null ? activeLabel ?? "" : activeLabel is null
                ? $"{state.Label} · 历史可用" : state.Label;
            line.ToolTip = state?.Details;
            AutomationProperties.SetName(line, state?.Details ?? line.Text);
            line.Visibility = paused || activeLabel is not null ? Visibility.Visible : Visibility.Collapsed;
            updateEmpty?.Invoke();
        }

        Updated += Render;
        owner.Closed += (_, _) => Updated -= Render;
        Render(Pause.Status(_clock.GetLocalNow()));
    }

    public void Dispose()
    {
        _disposed = true;
        Pause.Changed -= Refresh;
        _alarm.Stop();
        _alarm.Tick -= OnAlarm;
        Updated = null;
        AutoResumed = null;
    }
}
