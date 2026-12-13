using Shiyu.Core;

namespace Shiyu.Windows;

/// <summary>One pending notification on the message-window thread. Drop paused
/// updates before reading their contents, even if a retry would run after resume.</summary>
internal sealed class ClipboardReadQueue(RecordingPause? pause)
{
    internal readonly record struct Pending(string? SourceApp, string? SourceExe, uint Sequence, IntPtr Owner);
    // One immediate attempt plus seven short retries in each round. Waiting
    // belongs to the message pump, never to the thread dispatching hotkeys.
    private const int QuickRetries = 7;
    private static readonly uint[] BetweenRoundsMs = [100, 300, 800];
    private Pending? _pending;
    private int _quick;
    public int Retries { get; private set; }
    public long Generation { get; private set; }

    public bool Active(long generation, DateTimeOffset now)
        => generation == Generation && pause?.IsPaused(now) != true;

    public bool Begin(DateTimeOffset now)
    {
        Cancel();
        return pause?.IsPaused(now) != true;
    }

    public void Cancel()
    {
        Generation++;
        _pending = null;
        Retries = _quick = 0;
    }

    public uint? Defer(Pending request)
    {
        if (_quick == QuickRetries && Retries == BetweenRoundsMs.Length) return null;
        _pending = request;
        if (_quick++ < QuickRetries) return 15;
        _quick = 0;
        return BetweenRoundsMs[Retries++];
    }

    public Pending? Take(uint sequence, DateTimeOffset now)
    {
        var pending = _pending;
        _pending = null;
        return pending?.Sequence == sequence && pause?.IsPaused(now) != true ? pending : null;
    }
}
