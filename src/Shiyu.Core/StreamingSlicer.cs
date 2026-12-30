namespace Shiyu.Core;

/// <summary>
/// 把整段译文切成按序吐出的片段，让一次性到达的答案在面板里仍有"正在到来"
/// 的流式观感。原本是 <see cref="RelayBackend"/> 的私事（上游非流式，中转一次
/// 回完）；免费引擎的网页接口同样整块返回，票 41 把它抽出来共用，不另抄一份。
///
/// 只切不删：片段拼回必须与原文一字不差，丢一个换行都是破坏。
/// </summary>
internal static class StreamingSlicer
{
    /// <summary>
    /// 一片的最大长度：无标点的长句也切成几步到达，"流式"不能在极端
    /// 形状下退化成一次性甩一大块。
    /// </summary>
    internal const int MaxPieceChars = 160;

    /// <summary>片间小步节奏：够让译文"正在到来"，不至于拖慢总和。</summary>
    internal static readonly TimeSpan PieceInterval = TimeSpan.FromMilliseconds(35);

    /// <summary>
    /// 整段译文片间等待的总预算：片数由标点密度决定，不由内容量决定——5000 字
    /// 字幕体曾有 568 片，固定 35ms/片就是 19.4 秒纯等待，比真实网络耗时还长。
    /// 短译文（每片 35ms 也花不完预算）行为不变；片多时把整段片间等待压进这个
    /// 预算，按块均分、块内平分到各片间。
    /// </summary>
    internal static readonly TimeSpan TotalCadenceBudget = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// 低于计时器精度的片间隔不再真的等：实测 Windows 上 1ms 的 <c>Task.Delay</c>
    /// 平均要 1.5–2.3ms 才醒来，568 个这样的定时器会把 800ms 预算拖成数秒，而
    /// 面板按 40ms 节拍刷新，本来就分辨不出毫秒级间隔。这种块直接连续吐出，
    /// 整段仍是逐块渐进的。
    /// </summary>
    internal static readonly TimeSpan MinPacedInterval = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// 当前这一块里相邻两片之间该等多久：<paramref name="pieceCount"/> 是本块切出
    /// 的片数，<paramref name="chunkCount"/> 是整段流的总块数（免费引擎逐块产出，
    /// 传分块计划数；公共通道一次到齐，传 1），<paramref name="cap"/> 是调用方允许
    /// 的单片上限（生产恒为 <see cref="PieceInterval"/>；测试与注入的
    /// <c>pieceDelay</c> 可把它压得更小，零即完全不等）。
    ///
    /// 预算按块均分（<see cref="TotalCadenceBudget"/> / 总块数），块内片间平分，
    /// 且不超过 <paramref name="cap"/> 与 <see cref="PieceInterval"/> 中较小者：
    /// 片少时照旧 35ms；片多时线性压缩，整段所有块的片间等待合计不超过预算。
    /// 不足 <see cref="MinPacedInterval"/> 时返回零——与其让计时器把总时长拖出
    /// 预算，不如让这一块连续到达。
    /// </summary>
    internal static TimeSpan Cadence(int pieceCount, int chunkCount, TimeSpan cap)
    {
        if (pieceCount <= 1 || cap <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var ceiling = cap < PieceInterval ? cap : PieceInterval;
        var perChunkTicks = TotalCadenceBudget.Ticks / Math.Max(1, chunkCount);
        var intervalTicks = Math.Min(ceiling.Ticks, perChunkTicks / (pieceCount - 1));
        return intervalTicks < MinPacedInterval.Ticks
            ? TimeSpan.Zero
            : TimeSpan.FromTicks(intervalTicks);
    }

    /// <summary>
    /// 把片间节奏对到一条绝对时间表上的节拍器：第 k 次 <see cref="WaitNextAsync"/>
    /// 只等到这一片在时间表上的到期时刻（k × 本次间隔）为止；已经落后就直接返回，
    /// 不会把之前睡过头的时间再逐片补一遍。
    ///
    /// 为什么要对表：Windows 默认计时器粒度约 15.6ms，1–14ms 的 <c>Task.Delay</c>
    /// 实际都会被放大到 15.6ms 以上。逐片睡在 568 片的字幕流上会把 800ms 的预算
    /// 累成 6–9 秒；对表后，一次睡过头由后面几片零等待追回，整段片间等待仍封顶
    /// 在预算内，慢机器上也不会再叠出预算外的等待。
    /// </summary>
    internal sealed class CadencePacer
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly Func<TimeSpan> _cap;
        private readonly int _pieceCount;
        private readonly int _chunkCount;
        private TimeSpan _due;

        internal CadencePacer(Func<TimeSpan> cap, int pieceCount, int chunkCount)
        {
            _cap = cap;
            _pieceCount = pieceCount;
            _chunkCount = chunkCount;
        }

        /// <summary>为下一片计时：还没到时间表上的到期时刻才等待，否则立即返回。</summary>
        internal async ValueTask WaitNextAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var interval = Cadence(_pieceCount, _chunkCount, _cap());
            if (interval <= TimeSpan.Zero)
            {
                return;
            }

            _due += interval;
            var remaining = _due - _clock.Elapsed;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellation).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 句末标点（含引号收尾）与换行是天然的界，无标点的长句按
    /// <see cref="MaxPieceChars"/> 截断。
    /// </summary>
    internal static IReadOnlyList<string> Split(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var pieces = new List<string>();
        var start = 0;
        foreach (var end in TextBoundaries.SentenceEnds(text))
        {
            while (end - start > MaxPieceChars)
            {
                var cut = TextBoundaries.Fit(text, start, MaxPieceChars);
                pieces.Add(text[start..cut]);
                start = cut;
            }
            if (end > start) pieces.Add(text[start..end]);
            start = end;
        }
        return pieces;
    }
}
