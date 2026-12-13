#if DEBUG
using System.Diagnostics;
using System.Text;
using System.Windows.Threading;

namespace Shiyu.App;

// The clock is the one used for the actual wheel statistics, not a second
// approximation based on Task.Delay. All writes are on the window dispatcher.
internal sealed class WheelTimeline(Stopwatch clock, int delta)
{
    private readonly List<(int Number, long Post, long Start, long End)> _events = new(120);
    private readonly List<(long Start, long End, int Width, int Height)> _resizes = new(16);
    private readonly List<long> _frames = new(180);
    private readonly List<(long Start, long End, DispatcherPriority Priority)> _operations = new(768);
    private readonly long _begin = clock.ElapsedTicks;
    private long _edge;
    private long _stop;
    private long _resizeStart;

    internal int Delta => delta;
    internal void Handler(int number, long post, long start) => _events.Add((number, post, start, clock.ElapsedTicks));
    internal void Frame() => _frames.Add(clock.ElapsedTicks);
    internal void Operation(long start, long end, DispatcherPriority priority)
    {
        if (start >= _begin) _operations.Add((start, end, priority));
    }
    internal void ResizeStarted() => _resizeStart = clock.ElapsedTicks;
    internal void ResizeFinished(int width, int height) => _resizes.Add((_resizeStart, clock.ElapsedTicks, width, height));
    internal void ReachedEdge()
    {
        if (_edge == 0) _edge = clock.ElapsedTicks;
    }
    internal void Stop() => _stop = clock.ElapsedTicks;

    // Format only after the measured bursts, pan and frame subscription end.
    internal void WriteTo(StringBuilder log, string label)
    {
        log.Append(FormattableString.Invariant(
            $"trace|img={label}|delta={delta}|freq={Stopwatch.Frequency}|edge={_edge}|stop={_stop}|resize="));
        log.AppendJoin(';', _resizes.Select(r => $"{r.Start},{r.End},{r.Width},{r.Height}"));
        log.Append("|frames=").AppendJoin(',', _frames);
        log.Append("|events=").AppendJoin(';', _events.Select(e => $"{e.Number},{e.Post},{e.Start},{e.End}"));
        log.AppendLine();
        log.Append(FormattableString.Invariant($"work|img={label}|delta={delta}|freq={Stopwatch.Frequency}|ops="));
        log.AppendJoin(';', _operations.Select(o => $"{o.Start},{o.End},{(int)o.Priority}"));
        log.AppendLine();
    }
}
#endif
