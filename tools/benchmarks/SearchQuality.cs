using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Shiyu.Core;

// 固定答案集 v1：在改检索实现之前冻结。只走历史和窄条共用的 Find / CountMatching，
// 不是首屏耗时，也不接触用户的历史、截图或 OCR 服务。
internal static class SearchQuality
{
    private sealed record Sample(string Group, string Query, string Text,
        string? Note = null, string? Ocr = null, string Source = "notepad", string? Distractor = null);

    private static readonly Sample[] Tasks =
    [
        new("short", "周五", "请在周五之前确认交付时间。"),
        new("short", "航班", "航班改签确认单"),
        new("short", "税", "发票税率 6%"),
        new("short", "审阅", "请审阅最新版本的服务条款"),
        new("short", "回滚", "回滚", Distractor: "讨论回滚的备选步骤"),
        new("number", "009726", "订单号 009726"),
        new("number", "20261212", "附件 release-20261212.tar.gz"),
        new("number", "8.11.3", "lib-data 8.11.3 兼容性"),
        new("number", "2026 预算", "2026 年差旅预算"),
        new("number", "73091", "73091", Distractor: "工单 730912 跟踪"),
        new("version", "release-v2.md", @"D:\docs\release-v2.md"),
        new("version", "设计稿 最终", "新版设计稿 - 最终定版.pdf"),
        new("version", "rate limit", "HTTP 429 rate limit reached"),
        new("version", "beta-17", "beta-17", Distractor: "beta-170 测试日志"),
        new("version", "portal staging", "staging environment: https://portal.example.invalid"),
        new("note", "品牌蓝", "#2656CF", Note: "设计规范里的品牌蓝"),
        new("note", "周会", "https://meet.example.invalid/42", Note: "周会入口"),
        new("note", "客户 合同", "合同草案第七条", Note: "华东客户"),
        new("note", "英文落款", "Best regards,", Note: "常用英文落款"),
        new("note", "预付款", "30% on receipt", Note: "预付款"),
        new("ocr", "验收", "图片 101", Ocr: "项目验收单"),
        new("ocr", "CPU quota", "图片 102", Ocr: "Container CPU quota exhausted"),
        new("ocr", "车次 G123", "图片 103", Ocr: "车次：G123 一等座"),
        new("ocr", "A-109", "图片 104", Ocr: "会议室 A-109"),
        new("ocr", "退款", "图片 105", Ocr: "退款已完成"),
        new("source", "outlook", "Monday update", Source: "OUTLOOK"),
        new("source", "Figma", "Margin: 16px", Source: "Figma"),
        new("source", "Teams 排期", "明天讨论排期", Source: "ms-teams"),
        new("source", "Code 请求", "请求参数不完整", Source: "Code"),
        new("source", "powerpnt", "第一季度项目进展", Source: "POWERPNT"),
    ];

    public static int Run()
    {
        const int total = 20_000;
        const int goal = 27;
        if (Tasks.Length != 30 || Tasks.Select(t => t.Query).Distinct().Count() != Tasks.Length)
            throw new InvalidOperationException("The frozen query set was changed.");

        var root = Directory.CreateTempSubdirectory("shiyu-search-");
        try
        {
            using var store = EntryStore.Open(Path.Combine(root.FullName, "history.db"));
            var at = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
            var ids = new long[Tasks.Length];
            store.RunInTransaction(() =>
            {
                for (var i = 0; i < Tasks.Length; i++)
                {
                    var t = Tasks[i];
                    var entry = t.Ocr is null
                        ? store.Append(t.Text, t.Source, at.AddSeconds(i))
                        : store.AppendImage(t.Text, [1, 2, 3], Path.Combine(root.FullName, $"{i}.png"),
                            t.Source, at.AddSeconds(i), 800, 500);
                    ids[i] = entry.Id;
                }
                var n = Tasks.Length;
                foreach (var t in Tasks.Where(t => t.Distractor is not null))
                    for (var i = 0; i < 5; i++, n++)
                        store.Append($"{t.Distractor} #{i}", "editor", at.AddSeconds(n));

                string[] bodies = ["会议纪要整理", "service health report", "系统日志与重试", "version 8.11.2", "周一项目计划"];
                string[] apps = ["notepad", "browser", "editor", "explorer"];
                for (; n < total; n++)
                    store.Append($"{bodies[n % bodies.Length]} / batch-{n:D5}", apps[n % apps.Length], at.AddSeconds(n));
            });
            for (var i = 0; i < Tasks.Length; i++)
            {
                if (Tasks[i].Ocr is { } ocr) store.SetOcrText(ids[i], ocr);
                if (Tasks[i].Note is { } note) store.SetNote(ids[i], note);
            }

            if (store.Count() != total) throw new InvalidOperationException("Wrong seed size.");
            var hits = 0;
            var times = new List<double>();
            for (var i = 0; i < Tasks.Length; i++)
            {
                var sample = Tasks[i];
                var filter = new HistoryFilter { Query = sample.Query };
                var watch = Stopwatch.StartNew();
                var page = store.Find(filter, 100);
                var count = store.CountMatching(filter);
                times.Add(watch.Elapsed.TotalMilliseconds);
                if (page.Count != Math.Min(count, 100)) throw new InvalidOperationException($"Count mismatch: {sample.Query}");
                var rank = page.ToList().FindIndex(item => item.Id == ids[i]) + 1;
                if (rank is > 0 and <= 3) hits++;
                Console.WriteLine(FormattableString.Invariant(
                    $"{i + 1:D2} {sample.Group} | {sample.Query} | rank={(rank == 0 ? "miss" : rank)} | count={count} | {times[^1]:F1} ms"));
            }
            times.Sort();
            Console.WriteLine(FormattableString.Invariant(
                $"search-v1: rows={total} top3={hits}/{Tasks.Length} goal={goal} find+count P95={times[(int)Math.Ceiling(times.Count * .95) - 1]:F1} ms"));
            return hits >= goal ? 0 : 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
