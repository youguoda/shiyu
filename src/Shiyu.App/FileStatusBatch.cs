using System.IO;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// A page of cards or one preview. Register each miss at the same time as
/// the row takes its initial value. If another view fills the cache in the
/// meantime, that answer still needs to reach this view.
/// </summary>
internal sealed class FileStatusBatch(FileExistenceCache cache)
{
    private HashSet<string>? _missing;

    public FileVerdict? Read(string path)
    {
        var verdict = cache.Lookup(path);
        if (verdict is null) (_missing ??= new(StringComparer.OrdinalIgnoreCase)).Add(path);
        return verdict;
    }

    public void Resolve(Dispatcher dispatcher, BackfillGate gate, Action<IReadOnlyDictionary<string, FileVerdict>> publish)
    {
        if (_missing is not { } paths) return;
        _missing = null;
        var generation = gate.Epoch;
        Task.Run(() =>
        {
            var results = new Dictionary<string, FileVerdict>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (!gate.IsCurrent(generation)) return;
                if (cache.Lookup(path) is { } known)
                {
                    results[path] = known;
                    continue;
                }

                var file = File.Exists(path);
                var directory = !file && Directory.Exists(path);
                if (!gate.IsCurrent(generation)) return;
                cache.Record(path, file || directory, directory);
                results[path] = new FileVerdict(file || directory, directory);
            }
            dispatcher.BeginInvoke(() =>
            {
                if (gate.IsCurrent(generation)) publish(results);
            });
        });
    }
}
