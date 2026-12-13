#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal sealed partial class OcrModule
{
    // Exercise the on-demand reader, not just the engine. The row label never
    // contains the search terms. Each original is a separate synthetic PNG.
    internal async void ProbeOcrLibrary()
    {
        const int total = 250;
        var log = new StringBuilder();
        var shell = _shell!;
        var store = shell.Store;
        var archive = shell.Images;
        var rows = new List<Entry>();
        var phase = "start";
        try
        {
            log.AppendLine($"available={ImageText.Available}");
            if (!ImageText.Available) return;
            phase = "seed";
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < total; i++)
            {
                var png = RenderProbeImage($"拾语测试 12345  {i:D3}");
                var at = now.AddMilliseconds(i);
                rows.Add(store.AppendImage("fixture", png, archive.Save(png, at), "fixture", at, 640, 160));
                if (i % 10 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
            }

            var candidates = store.ImagesAwaitingText(BackfillLimit).Select(row => row.Id);
            log.AppendLine($"queue={candidates.SequenceEqual(rows.AsEnumerable().Reverse().Take(BackfillLimit).Select(row => row.Id))}");
            var disabled = await ReadAsync(rows[0].Id, available: false);
            var untouched = disabled.Text is null && disabled.Problem?.Contains("语言包") == true
                && store.Get(rows[0].Id) is { OcrText: null };
            phase = "read";
            var read = 0;
            var cached = 0;
            var watch = Stopwatch.StartNew();
            foreach (var row in rows)
            {
                var text = (await TextOfAsync(row.Id)).Text;
                if (text?.Contains("测试", StringComparison.Ordinal) == true && text.Contains("12345", StringComparison.Ordinal))
                    read++;
                if (!archive.Delete(row.OriginalPath!)) throw new IOException();
                store.ClearOriginal(row.Id);
                if (!string.IsNullOrEmpty(text) && (await TextOfAsync(row.Id)).Text == text) cached++;
            }
            watch.Stop();
            phase = "search";
            var hits = store.Find(new HistoryFilter { Query = "测试 12345" }, total + 1);
            log.AppendLine($"read={read == total}");
            log.AppendLine($"cached={cached == total}");
            var offline = await ReadAsync(rows[0].Id, available: false);
            log.AppendLine($"language={untouched && offline.Text?.Contains("12345") == true}");
            log.AppendLine($"search={hits.Select(row => row.Id).SequenceEqual(rows.AsEnumerable().Reverse().Select(row => row.Id))}");
            log.AppendLine($"images={total}|recognized={read}|cached={cached}|found={hits.Count}|ms={watch.ElapsedMilliseconds}");

            phase = "missing";
            var missing = store.AppendImage("file gone", [1], rows[0].OriginalPath!, "fixture", now);
            var absent = await TextOfAsync(missing.Id);
            store.ClearOriginal(missing.Id);
            var swept = await TextOfAsync(missing.Id);
            log.AppendLine($"missing={absent.Problem?.Contains("找不到") == true && swept.Problem?.Contains("清理") == true && store.Get(missing.Id) is { OcrText: null }}");
            store.SetOcrText(missing.Id, "");
            log.AppendLine($"empty={await TextOfAsync(missing.Id) is { Text: "", Problem: null }}");
        }
        catch (Exception failure)
        {
            // expected: a failed run is reported to the runner without any image content.
            log.AppendLine($"error={phase}:{failure.GetType().Name}");
        }
        finally
        {
            foreach (var row in rows) archive.Delete(row.OriginalPath!);
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "ocr-library.log"), log.ToString());
        }
    }
}
#endif
