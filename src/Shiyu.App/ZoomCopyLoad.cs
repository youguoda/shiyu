#if DEBUG
using System.IO;
using System.Text;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

public partial class App
{
    // Same store and normal Changed -> bar refresh path as a live session,
    // but the only input port is an in-memory monitor fed by the seeded PNG.
    internal sealed class ZoomCopyLoad : IDisposable
    {
        private readonly MemoryMonitor _monitor = new();
        private readonly EntryStore _store;
        private readonly ClipboardPipeline _pipeline;
        private readonly string _path;
        private readonly byte[] _png;
        private readonly List<int> _ticks = new(3);
        private int _burst;
        private string Source => $"zoom-mix-{_burst}";

        internal ZoomCopyLoad(AppShell shell)
        {
            if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard
                || shell.Clipboard is not null || shell.Pipeline is not null
                || DebugOverrides.ProbeDirectory is not { } directory || shell.Store.Count() != 18)
                throw new InvalidOperationException("invalid-zoom-load");
            _store = shell.Store;
            _path = Path.Combine(directory, "images", "probe-image-03.png");
            _png = File.ReadAllBytes(_path);
            _pipeline = new ClipboardPipeline(_monitor, _store, TimeProvider.System, shell.Exclusions, shell.Images)
                { OfferBadges = false, Pause = shell.Recording.Pause };
        }

        internal void Copy(int handled)
        {
            _ticks.Add(handled);
            _monitor.Copy(_ticks.Count switch
            {
                1 => new ClipboardSnapshot(Source, Source, false),
                2 => new ClipboardSnapshot("", Source, false) { Image = WindowsClipboardImage.ProbePng(_png) },
                3 => new ClipboardSnapshot("", Source, false) { Files = [_path] },
                _ => throw new InvalidOperationException("extra-copy"),
            });
        }

        // Verify outside the stopwatch segment, without waiting for a missed
        // refresh to catch up or reading any system clipboard state.
        internal void Verify(StringBuilder log, string label, int delta, bool pinned, IReadOnlyList<BarCard> rows)
        {
            var latest = _store.Recent(4).Where(e => !e.IsPinned).Take(3).ToList();
            var order = _pipeline.Idle.IsCompletedSuccessfully && latest.Count == 3
                && latest.All(e => e.SourceApp == Source)
                && latest[0] is { Kind: EntryKind.Files, Files: [var file] } && file == _path
                && latest[1] is { Kind: EntryKind.Image, ImageWidth: 900, ImageHeight: 300, HasOriginal: true }
                && latest[2].Kind == EntryKind.Text && latest[2].Text == Source;
            var refreshed = rows.Take(3).Select(r => r.Id).SequenceEqual(latest.Select(e => e.Id));
            log.AppendLine($"mix|img={label}|delta={delta}|ticks={string.Join(',', _ticks)}|entries={_store.Count()}|order={order}|refreshed={refreshed}|pinned={pinned}");
            _ticks.Clear();
            _burst++;
        }

        public void Dispose() => _pipeline.Dispose();
    }
}
#endif
