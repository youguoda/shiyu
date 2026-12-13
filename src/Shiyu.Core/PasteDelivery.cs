namespace Shiyu.Core;

/// <summary>Only a verified external destination may receive a paste.</summary>
public enum PasteDestination
{
    Unavailable,
    Elevated,
    Changed,
    Ready,
}

public interface IPasteTarget
{
    /// <summary>Resolve the original destination once. Never redirect to a different foreground window.</summary>
    PasteDestination PrepareForPaste();

    /// <summary>Read-only check at dispatch, after any modifier waits and clipboard work.</summary>
    bool CanReceivePaste { get; }
}

/// <summary>History payloads. Guarded writes compare the sequence inside the clipboard lock.</summary>
public interface IHistoryClipboard
{
    uint SequenceNumber();
    bool SetText(string text, uint? expectedSequence = null);
    bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null);
    bool SetImage(byte[] png, uint? expectedSequence = null);
    bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null);
}

public enum PasteOutcome
{
    NothingToPaste,
    Pasted,
    CopiedOnly,
    KeystrokeFailed,
    ClipboardUnavailable,
    ClipboardChanged,
}

/// <summary>Sequence belongs to this specific write; only a sent paste can schedule restoration.</summary>
public readonly record struct PasteDelivery(
    PasteOutcome Outcome, PasteDestination Destination = PasteDestination.Unavailable, uint Sequence = 0)
{
    public bool Copied => Outcome is PasteOutcome.Pasted or PasteOutcome.CopiedOnly or PasteOutcome.KeystrokeFailed;

    public string Feedback(string content) => Outcome switch
    {
        PasteOutcome.ClipboardChanged => "剪贴板已有新内容，已保留，未粘贴。",
        PasteOutcome.ClipboardUnavailable => "没能写入剪贴板，请重试。",
        PasteOutcome.CopiedOnly when Destination == PasteDestination.Elevated =>
            $"目标程序权限更高，已复制{content}，请在目标窗口按 Ctrl+V。",
        PasteOutcome.CopiedOnly when Destination == PasteDestination.Changed =>
            $"前台窗口已切换，已复制{content}，请手动粘贴。",
        PasteOutcome.CopiedOnly => $"无法确认原窗口，已复制{content}，请手动粘贴。",
        PasteOutcome.KeystrokeFailed => $"未能发送粘贴操作，已复制{content}，请手动粘贴。",
        PasteOutcome.NothingToPaste => "没有可粘贴的内容。",
        _ => string.Empty,
    };
}

public sealed partial class SelectionCapture
{
    public uint ClipboardSequence => platform.ClipboardSequenceNumber();

    /// <summary>
    /// One path for the bar, the history batch and reverse input. The writer
    /// must also compare the expected sequence while holding the clipboard.
    /// A changed target allows copy only; a changed clipboard forbids both.
    /// </summary>
    public PasteDelivery PasteTo(IPasteTarget target, uint expected, Func<uint, bool> write)
    {
        if (expected == 0) return new(PasteOutcome.ClipboardUnavailable);
        if (ClipboardSequence != expected) return new(PasteOutcome.ClipboardChanged);
        var destination = target.PrepareForPaste();
        if (destination == PasteDestination.Ready) AwaitModifiersReleased();
        if (ClipboardSequence != expected) return new(PasteOutcome.ClipboardChanged);

        bool written;
        try
        {
            written = write(expected);
        }
        catch (ClipboardUnavailableException)
        {
            written = false;
        }

        var sequence = ClipboardSequence;
        if (!written)
        {
            if (sequence != expected && !platform.OwnsClipboard()) return new(PasteOutcome.ClipboardChanged);
            return new(PasteOutcome.ClipboardUnavailable, destination, sequence);
        }

        if (destination == PasteDestination.Ready && !target.CanReceivePaste) destination = PasteDestination.Changed;
        if (sequence == 0 || !platform.OwnsClipboard() || ClipboardSequence != sequence)
            return new(PasteOutcome.ClipboardChanged);
        if (destination != PasteDestination.Ready) return new(PasteOutcome.CopiedOnly, destination, sequence);

        try
        {
            platform.SendPasteKeystroke();
            return new(PasteOutcome.Pasted, destination, sequence);
        }
        catch (ClipboardUnavailableException)
        {
            return new(PasteOutcome.KeystrokeFailed, destination, sequence);
        }
    }
}
