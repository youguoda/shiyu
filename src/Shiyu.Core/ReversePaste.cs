namespace Shiyu.Core;

/// <summary>
/// 回贴时拾语对剪贴板做的四件事（票 43），Windows 层用 <c>WindowsClipboardWriter</c> 实现。
/// 写入与还原都经同一个写入器——拾语作为剪贴板 owner，监听按 owner 跳过它们：
/// <b>不产生历史条目，也不弹徽标</b>。
/// </summary>
public interface IReversePasteClipboard
{
    /// <summary>快照现在的剪贴板。读不了（别的进程占着）给 null。带排除标记的快照不读内容。</summary>
    ClipboardBackup? Backup();

    /// <summary>把文字写上剪贴板。写不上给 false。</summary>
    bool Write(string text, uint? expectedSequence = null);

    uint SequenceNumber();

    /// <summary>把快照写回去。写不回去给 false。</summary>
    bool Restore(ClipboardBackup backup, uint? expectedSequence = null);
}

/// <summary>等 <see cref="ReversePaste.RestoreDelay"/> 之后凭它决定还不还原。</summary>
public sealed record PendingRestore(ClipboardBackup Backup, uint SequenceAfterWrite);

/// <param name="Pending">只有贴出去了、而且有东西可还时才有。</param>
public readonly record struct ReversePasteResult(PasteDelivery Delivery, PendingRestore? Pending)
{
    public PasteOutcome Outcome => Delivery.Outcome;
}

/// <param name="Restored">真的写回去了。裁决是 Restore 而这里是 false，说明写回失败了。</param>
public readonly record struct SettleResult(RestoreVerdict Verdict, bool Restored);

/// <summary>
/// 反向输入框的回贴（票 43）：快照 → 写入译文 → 记序列号 → 发 Ctrl+V → 400ms 后有条件还原。
///
/// 目标确认与剪贴板竞争经 <see cref="SelectionCapture.PasteTo"/>，与窄条、历史窗口一致。
/// 窄条粘贴不还原，因为把内容留在剪贴板上是剪贴板管理器的本分；这里的结果只是"运输"，
/// 不该占掉用户原来的剪贴板——除非用户开了「自动复制译文」，见 <see cref="Send"/> 的 keep。
/// </summary>
public sealed class ReversePaste(IReversePasteClipboard clipboard, SelectionCapture capture)
{
    /// <summary>
    /// 贴出去之后等多久才还原：等目标程序把剪贴板读走（取自 Xtranslate 的 400ms）。太短，
    /// 慢的应用会读到被还原的旧内容；实机若出现"贴出来的是旧内容"，加大它。
    /// </summary>
    public static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(400);

    public uint ClipboardSequence => clipboard.SequenceNumber();

    /// <param name="keep">
    /// 「自动复制译文」开着（用户需求 2026-10-05）：贴完之后译文留在剪贴板上，不安排还原——
    /// 此时它不再只是"运输"，而是用户要留下的东西。写入失败时的立刻还原照旧。
    /// </param>
    public ReversePasteResult Send(string text, IPasteTarget target, uint expectedSequence, bool keep = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(new(PasteOutcome.NothingToPaste), null);
        }

        ClipboardBackup? backup = null;
        var delivery = capture.PasteTo(target, expectedSequence, expected =>
        {
            backup = clipboard.Backup();
            return clipboard.Write(text, expected);
        });

        if (delivery.Outcome == PasteOutcome.ClipboardUnavailable && backup is not null)
        {
            // A failed write might already have cleared the clipboard. Use
            // the same guarded restore as the delayed path, never a blind write.
            Settle(new PendingRestore(backup, delivery.Sequence));
        }

        var pending = delivery.Outcome == PasteOutcome.Pasted && !keep && backup is not null
            ? new PendingRestore(backup, delivery.Sequence) : null;
        return new(delivery, pending);
    }

    /// <summary>
    /// 回不到原窗口、不敢发 Ctrl+V 时（会贴进别的窗口）：只把译文写进剪贴板，让用户手动贴。
    /// 不还原——此刻用户要的恰恰是它。
    /// </summary>
    public bool Leave(string text) => !string.IsNullOrWhiteSpace(text) && clipboard.Write(text);

    /// <summary>
    /// <see cref="RestoreDelay"/> 之后调用：序列号没变才还原，带排除标记的、有写不回去的格式的不还。
    /// </summary>
    public SettleResult Settle(PendingRestore pending)
    {
        var verdict = ClipboardRestore.Decide(
            pending.Backup, pending.SequenceAfterWrite, clipboard.SequenceNumber());

        if (verdict != RestoreVerdict.Restore) return new(verdict, false);
        if (clipboard.Restore(pending.Backup, pending.SequenceAfterWrite)) return new(verdict, true);
        return new(clipboard.SequenceNumber() != pending.SequenceAfterWrite
            ? RestoreVerdict.SkipChangedSinceWrite : RestoreVerdict.Restore, false);
    }
}
