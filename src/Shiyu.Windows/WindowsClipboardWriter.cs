using System.Runtime.InteropServices;
using Shiyu.Core;

namespace Shiyu.Windows;

internal sealed record ClipboardWritePort(
    Func<bool> Open, Action Close, Action<TimeSpan> Wait, Func<uint> Sequence, Func<bool> Empty,
    Func<byte[], IntPtr> Allocate, Func<uint, IntPtr, bool> Publish, Action<IntPtr> Free);

/// <summary>
/// Puts text on the clipboard on Shiyu's behalf — re-copying an entry from the
/// library, and later restoring what a capture borrowed.
/// </summary>
public sealed class WindowsClipboardWriter : IHistoryClipboard
{
    private readonly ClipboardWritePort _port;

    public WindowsClipboardWriter(MessageWindow window)
        : this(new ClipboardWritePort(
            () => NativeMethods.OpenClipboard(window.Handle), () => NativeMethods.CloseClipboard(),
            Thread.Sleep, NativeMethods.GetClipboardSequenceNumber, NativeMethods.EmptyClipboard, AllocateBytes,
            (format, handle) => NativeMethods.SetClipboardData(format, handle) != IntPtr.Zero,
            handle => NativeMethods.GlobalFree(handle)))
    {
    }

    internal WindowsClipboardWriter(ClipboardWritePort port) => _port = port;

    private const int OpenAttempts = 8;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(15);

    private static readonly uint HtmlFormat =
        NativeMethods.RegisterClipboardFormatW("HTML Format");

    private static readonly uint RtfFormat =
        NativeMethods.RegisterClipboardFormatW("Rich Text Format");

    // 写秘密时附上的三个标记（Windows 的约定，密码管理器复制口令时同样这么做）：剪贴板工具一律
    // 跳过；Win+V 剪贴板历史不收；不上传云剪贴板。
    private static readonly uint ExcludeFromMonitorsFormat =
        NativeMethods.RegisterClipboardFormatW(ClipboardFormats.ExcludeFromMonitorsFormat);

    private static readonly uint HistoryFormat =
        NativeMethods.RegisterClipboardFormatW(ClipboardFormats.CanIncludeInHistoryFormat);

    private static readonly uint CloudFormat =
        NativeMethods.RegisterClipboardFormatW("CanUploadToCloudClipboard");

    private static readonly uint PngFormat =
        NativeMethods.RegisterClipboardFormatW("PNG");

    private const uint CfDib = 8;

    public uint SequenceNumber() => _port.Sequence();

    /// <summary>
    /// Returns whether the text made it onto the clipboard. Failure here is
    /// ordinary contention — another process holding the clipboard — and the
    /// caller is expected to tell the user rather than pretend it worked.
    /// </summary>
    public bool SetText(string text, uint? expectedSequence = null) => SetRich(text, null, null, expectedSequence);

    // Compare after acquiring the clipboard, including after retries. A new
    // copy while preparing the data or waiting for a lock always wins.
    private bool WithClipboard(uint? expectedSequence, Func<bool> write)
    {
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (!_port.Open())
            {
                if (attempt + 1 < OpenAttempts) _port.Wait(RetryDelay);
                continue;
            }

            try
            {
                if (expectedSequence is { } expected && (expected == 0 || _port.Sequence() != expected)) return false;
                return write();
            }
            finally
            {
                _port.Close();
            }
        }
        return false;
    }

    // A failed placement does not transfer ownership to Windows. Release the
    // allocation in that case, including when clearing the old payload fails.
    private bool Place(uint format, byte[] data, bool replace = false)
    {
        if (format == 0) return false;
        var handle = _port.Allocate(data);
        if (handle == IntPtr.Zero) return false;
        var transferred = false;
        try
        {
            transferred = (!replace || _port.Empty()) && _port.Publish(format, handle);
            return transferred;
        }
        finally
        {
            if (!transferred) _port.Free(handle);
        }
    }

    /// <summary>
    /// Puts a secret on the clipboard — the 「复制」 beside a saved API key
    /// (用户需求 2026-10-10). Written as Shiyu's own (so its own history skips
    /// it) and carrying the exclusion markers, so neither Windows' clipboard
    /// history, the cloud clipboard, nor any other clipboard manager keeps a
    /// copy of the key.
    /// </summary>
    public bool SetSecret(string text)
        => WithClipboard(null, () =>
        {
            if (!Place(NativeMethods.CfUnicodeText, Unicode(text), replace: true)) return false;
            // Markers are best effort and must be placed before closing.
            Place(ExcludeFromMonitorsFormat, [0]);
            Place(HistoryFormat, BitConverter.GetBytes(0));
            Place(CloudFormat, BitConverter.GetBytes(0));
            return true;
        });

    /// <summary>
    /// Writes a rich entry back: the plain text always, the HTML and RTF forms
    /// when the entry carries them. The plain form is written even on a rich
    /// paste on purpose — pasting into a plain editor must produce text, not
    /// blank, and a plain editor reading only the HTML format would otherwise
    /// find nothing it understands.
    /// </summary>
    public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null)
        => WithClipboard(expectedSequence, () =>
        {
            if (!Place(NativeMethods.CfUnicodeText, Unicode(text), replace: true)) return false;
            // Nonessential formats share the open. If one is refused,
            // the Unicode text is still available.
            if (html is { Length: > 0 })
                Place(HtmlFormat, System.Text.Encoding.UTF8.GetBytes(ClipboardHtml.WrapFragment(html) + '\0'));
            if (rtf is { Length: > 0 })
                Place(RtfFormat, System.Text.Encoding.UTF8.GetBytes(rtf + '\0'));
            return true;
        });

    /// <summary>
    /// Writes an image back as both the "PNG" registered format and CF_DIB:
    /// modern targets (browsers, chat apps) read the PNG, everything else the
    /// DIB. The bytes are decoded and packed before the clipboard is opened —
    /// the expensive half never runs under the open.
    /// </summary>
    public bool SetImage(byte[] png, uint? expectedSequence = null)
    {
        byte[] dib;
        try
        {
            using var stream = new System.IO.MemoryStream(png);
            var decoded = System.Windows.Media.Imaging.BitmapFrame.Create(
                stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            dib = WindowsClipboardImage.BuildDib(decoded);
        }
        catch (Exception failure)
        {
            // expected: 字节解不出一张图——调用方按失败说一声。
            Shiyu.Core.Log.Event(Shiyu.Core.LogEvent.OpenLinkFailed, failure, ("clipboard", 3));
            return false;
        }

        return WithClipboard(expectedSequence, () =>
        {
            // Always offer both formats. Either one is a valid image.
            var pngPlaced = Place(PngFormat, png, replace: true);
            var dibPlaced = Place(CfDib, dib, replace: !pngPlaced);
            return pngPlaced || dibPlaced;
        });
    }

    /// <summary>
    /// Writes a file list back as CF_HDROP, so a paste into Explorer produces
    /// the files themselves.
    /// </summary>
    public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        // DROPFILES: 20-byte header and a wide double-null-terminated list.
        var content = Unicode(string.Join('\0', paths) + '\0');
        var bytes = new byte[20 + content.Length];
        BitConverter.GetBytes(20).CopyTo(bytes, 0);
        BitConverter.GetBytes(1).CopyTo(bytes, 16); // fWide
        content.CopyTo(bytes, 20);
        return WithClipboard(expectedSequence, () => Place(NativeMethods.CfHdrop, bytes, replace: true));
    }

    /// <summary>Leaves the clipboard empty, as opposed to holding an empty string.</summary>
    public bool Clear(uint? expectedSequence = null)
        => WithClipboard(expectedSequence, _port.Empty);

    private static byte[] Unicode(string text) => System.Text.Encoding.Unicode.GetBytes(text + '\0');

    private static IntPtr AllocateBytes(byte[] bytes)
    {
        // GMEM_MOVEABLE is required: the clipboard takes ownership of the block
        // and frees it itself.
        var handle = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (UIntPtr)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
            return IntPtr.Zero;
        }

        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }

        return handle;
    }
}
