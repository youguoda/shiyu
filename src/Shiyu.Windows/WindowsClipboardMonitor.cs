using System.ComponentModel;
using System.Runtime.InteropServices;
using Shiyu.Core;

namespace Shiyu.Windows;

internal sealed record ClipboardReadPort(
    Func<uint> Sequence, Func<IntPtr> Owner, Func<(string? Name, string? ExePath)> Foreground,
    Func<bool> Open, Action Close, Func<bool> Excluded,
    Func<string?> Text, Func<string?> Html, Func<string?> Rtf, Func<IReadOnlyList<string>> Files, Func<IClipboardImage?> Image,
    Func<IntPtr, uint, bool> Schedule, Action<IntPtr> Cancel);

/// <summary>
/// Turns Windows clipboard notifications into <see cref="ClipboardSnapshot"/>.
///
/// Uses <c>AddClipboardFormatListener</c>, the modern notification mechanism —
/// not the legacy <c>SetClipboardViewer</c> chain, where one badly behaved
/// application can break notifications for everyone downstream of it.
/// </summary>
public sealed class WindowsClipboardMonitor : IClipboardMonitor, IDisposable
{
    /// <summary>
    /// The registered formats an application uses to ask that its clipboard
    /// content be left out of clipboard history. Documented under "Cloud
    /// Clipboard and Clipboard History Formats"; honouring them is a
    /// convention rather than something Windows enforces, so it is Shiyu's
    /// own decision to respect them — and with an unencrypted history, not
    /// respecting them is not a defensible option.
    /// </summary>
    private static readonly uint ExcludeFromMonitorsFormat =
        NativeMethods.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");

    private static readonly uint CanIncludeInHistoryFormat =
        NativeMethods.RegisterClipboardFormatW("CanIncludeInClipboardHistory");

    // CanUploadToCloudClipboard is deliberately not consulted: it governs
    // synchronisation to the user's other devices, which Shiyu never does.
    // Treating it as a request for local secrecy would punch holes in the
    // history for content the user has every reason to expect to find there.

    private readonly MessageWindow? _window;
    private readonly IntPtr _handle;
    private readonly ClipboardReadPort _port;
    private bool _disposed;
    private bool _reading;
    private readonly ClipboardReadQueue _reads;

    // KillTimer does not remove WM_TIMER messages already in the queue.
    // Use a fresh id even when reattaching a listener to the same window.
    private static int _nextTimer = 0x5358;
    private IntPtr _timer;

    private static readonly uint HtmlFormat =
        NativeMethods.RegisterClipboardFormatW("HTML Format");

    private static readonly uint RtfFormat =
        NativeMethods.RegisterClipboardFormatW("Rich Text Format");

    public event Action<ClipboardSnapshot>? Changed;

    public WindowsClipboardMonitor(MessageWindow window, RecordingPause? pause = null)
        : this(window.Handle, new ClipboardReadPort(
            NativeMethods.GetClipboardSequenceNumber, NativeMethods.GetClipboardOwner, ForegroundApplication.Current,
            () => NativeMethods.OpenClipboard(window.Handle), () => NativeMethods.CloseClipboard(), IsExcludedByMarker,
            ReadUnicodeText, ReadFormatted, () => ReadString(RtfFormat), ReadFileDrop, WindowsClipboardImage.FromOpenClipboard,
            (id, delay) => NativeMethods.SetTimer(window.Handle, id, delay, IntPtr.Zero) != IntPtr.Zero,
            id => NativeMethods.KillTimer(window.Handle, id)), pause)
    {
        if (!NativeMethods.AddClipboardFormatListener(window.Handle))
        {
            throw new InvalidOperationException(
                "Could not subscribe to clipboard notifications.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        }
        _window = window;
        _window.MessageReceived += OnMessage;
    }

    internal WindowsClipboardMonitor(IntPtr handle, ClipboardReadPort port, RecordingPause? pause = null)
    {
        _handle = handle;
        _port = port;
        _reads = new ClipboardReadQueue(pause);
    }

    internal void OnMessage(WindowMessage message)
    {
        if (_disposed) return;
        if (message.Id == NativeMethods.WmTimer && _timer != 0 && message.WParam == _timer)
        {
            message.Handle();
            CancelTimer();
            if (_reads.Take(_port.Sequence(), DateTimeOffset.UtcNow) is { } pending)
                TryRead(pending, _reads.Generation);
            return;
        }

        if (message.Id != NativeMethods.WmClipboardUpdate) return;
        message.Handle();
        CancelTimer();
        if (!_reads.Begin(DateTimeOffset.UtcNow)) return;

        // Bind the origin to this copy before foreground lookup can race another
        // update. A null owner is legal; our own window means a write or restore.
        var generation = _reads.Generation;
        var sequence = _port.Sequence();
        var owner = _port.Owner();
        if (sequence == 0 || owner == _handle) return;
        var (app, exe) = _port.Foreground();
        TryRead(new(app, exe, sequence, owner), generation);
    }

    private void CancelTimer()
    {
        if (_timer == 0) return;
        var id = _timer;
        _timer = 0;
        _port.Cancel(id);
    }

    private void TryRead(ClipboardReadQueue.Pending request, long generation)
    {
        bool Current() => _reads.Active(generation, DateTimeOffset.UtcNow)
            && _port.Sequence() == request.Sequence && _port.Owner() == request.Owner;

        if (!Current()) return;
        // A delayed render may pump another notification on this same thread.
        // Let the outer read release the clipboard before trying the new one.
        if (_reading)
        {
            Retry(request);
            return;
        }

        ClipboardSnapshot? snapshot;
        var opened = false;
        _reading = true;
        try
        {
            opened = _port.Open();
            if (!opened)
            {
                if (Current()) Retry(request);
                return;
            }
            // Validate under the lock, before GetClipboardData: a legitimate
            // delayed render can advance the sequence during the read itself.
            if (!Current() || _port.Excluded()) return;
            snapshot = ReadPayload(request, generation);
        }
        finally
        {
            if (opened) _port.Close();
            _reading = false;
        }

        if (snapshot is not null && _reads.Active(generation, DateTimeOffset.UtcNow))
            Changed?.Invoke(snapshot);
    }

    private void Retry(ClipboardReadQueue.Pending request)
    {
        if (_reads.Defer(request) is { } delay)
        {
            var id = Interlocked.Increment(ref _nextTimer);
            if (id == 0) id = Interlocked.Increment(ref _nextTimer);
            if (_port.Schedule(id, delay))
            {
                _timer = id;
                return;
            }
        }
        var retries = _reads.Retries;
        _reads.Cancel();
        Log.Event(LogEvent.ClipboardReadMissed, ("rereads", retries));
    }

    // Only request the winning format and its companions while open. Image
    // decoding and fingerprinting still happen on the pipeline's worker.
    private ClipboardSnapshot? ReadPayload(ClipboardReadQueue.Pending request, long generation)
    {
        bool Active() => _reads.Active(generation, DateTimeOffset.UtcNow);
        if (!Active()) return null;
        if (_port.Text() is { Length: > 0 } text)
        {
            if (!Active()) return null;
            var html = _port.Html();
            if (!Active()) return null;
            return new(text, request.SourceApp, false)
            {
                SourceExePath = request.SourceExe, Html = html, Rtf = _port.Rtf(),
            };
        }
        if (!Active()) return null;
        if (_port.Files() is { Count: > 0 } files)
            return new("", request.SourceApp, false) { SourceExePath = request.SourceExe, Files = files };
        if (!Active() || _port.Image() is not { } image) return null;
        return new("", request.SourceApp, false) { SourceExePath = request.SourceExe, Image = image };
    }

    /// <summary>
    /// The CF_HDROP file list, when the clipboard carries one. Requires the
    /// clipboard to already be open.
    /// </summary>
    internal static IReadOnlyList<string> ReadFileDrop()
    {
        var handle = NativeMethods.GetClipboardData(NativeMethods.CfHdrop);
        if (handle == IntPtr.Zero)
        {
            return [];
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return [];
        }

        try
        {
            // DROPFILES: DWORD pFiles (offset to the list), POINT pt, BOOL
            // fNC, BOOL fWide — twenty bytes in total, with fWide at 16.
            // Reading the flag from the wrong offset decodes every list as
            // ANSI and turns wide-char paths into single-character garbage.
            var offset = Marshal.ReadInt32(pointer);
            var wide = Marshal.ReadInt32(pointer, 16) != 0;
            var list = pointer + offset;

            var paths = new List<string>();
            var step = 0;

            while (true)
            {
                var path = wide
                    ? Marshal.PtrToStringUni(list + step * 2)
                    : Marshal.PtrToStringAnsi(list + step);
                if (string.IsNullOrEmpty(path))
                {
                    break;
                }

                paths.Add(path);

                // Advances in list units: wide chars for the wide form; for
                // the legacy ANSI form the converted length is the byte count
                // for the paths that still use it (ASCII ones, in practice).
                step += path.Length + 1;
            }

            return paths;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    /// <summary>Requires the clipboard to already be open.</summary>
    internal static bool IsExcludedByMarker()
    {
        if (NativeMethods.IsClipboardFormatAvailable(ExcludeFromMonitorsFormat))
        {
            return true;
        }

        // Documented as a serialized DWORD: zero means keep it out of history,
        // one means the application explicitly wants it kept.
        return ReadDword(CanIncludeInHistoryFormat) == 0;
    }

    /// <summary>Requires the clipboard to already be open.</summary>
    internal static uint? ReadDword(uint format)
    {
        if (!NativeMethods.IsClipboardFormatAvailable(format))
        {
            return null;
        }

        var handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero || (ulong)NativeMethods.GlobalSize(handle) < sizeof(uint))
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return unchecked((uint)Marshal.ReadInt32(pointer));
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    /// <summary>Requires the clipboard to already be open.</summary>
    internal static string? ReadUnicodeText()
    {
        var handle = NativeMethods.GetClipboardData(NativeMethods.CfUnicodeText);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    /// <summary>
    /// The copy's HTML fragment, when the source published one. Only the
    /// fragment is kept — the header is transport, not content.
    /// </summary>
    internal static string? ReadFormatted()
    {
        var bytes = ReadBytes(HtmlFormat);
        return bytes is null ? null : ClipboardHtml.ExtractFragment(bytes);
    }

    /// <summary>Requires the clipboard to already be open.</summary>
    internal static string? ReadString(uint format)
    {
        var bytes = ReadBytes(format);
        return bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    /// <summary>Requires the clipboard to already be open.</summary>
    private static byte[]? ReadBytes(uint format)
    {
        var handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = (int)NativeMethods.GlobalSize(handle);
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            return bytes;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reads.Cancel();
        CancelTimer();
        if (_window is not null)
        {
            _window.MessageReceived -= OnMessage;
            NativeMethods.RemoveClipboardFormatListener(_handle);
        }
    }
}
