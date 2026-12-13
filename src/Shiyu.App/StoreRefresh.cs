using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>One window's subscription to the history store. Begin before
/// loading the page; end before discarding it. A background image or cleanup
/// write never belongs to a synchronous edit on the UI thread.</summary>
internal sealed class StoreRefresh(EntryStore store, Dispatcher dispatcher, Action<bool> refresh)
{
    private sealed class View
    {
        internal int Queued;
    }

    private volatile View? _view;
    private int _ownWrites;

    internal bool Active => _view is not null;

    internal void Begin()
    {
        dispatcher.VerifyAccess();
        if (_view is null) store.Changed += Changed;
        _view = new View();
    }

    internal void End()
    {
        dispatcher.VerifyAccess();
        if (_view is null) return;
        _view = null;
        store.Changed -= Changed;
    }

    internal void SelfWrite(Action write)
    {
        dispatcher.VerifyAccess();
        _ownWrites++;
        try { write(); }
        finally { _ownWrites--; }
    }

    private void Changed()
    {
        if (_view is not { } view) return;
        if (dispatcher.CheckAccess())
        {
            refresh(_ownWrites > 0);
            return;
        }

        // Each reload reads the current page. Coalesce only until the read
        // begins; an event during that read must schedule another refresh.
        if (Interlocked.Exchange(ref view.Queued, 1) != 0) return;
        dispatcher.BeginInvoke(() =>
        {
            if (_view != view) return;
            Interlocked.Exchange(ref view.Queued, 0);
            refresh(false);
        });
    }
}
