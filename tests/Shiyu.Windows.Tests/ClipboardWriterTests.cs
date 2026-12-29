using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

// Exercise the actual Windows writer without opening, reading or replacing the
// machine clipboard. Tokens stand in for global allocations in the native port.
[Collection("Clipboard diagnostics")]
public sealed class ClipboardWriterTests
{
    private static readonly byte[] OnePixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private sealed class Diagnostics : ILogSink
    {
        public List<string> Lines { get; } = [];
        public void WriteLine(string line) => Lines.Add(line);
    }

    private sealed class Fixture
    {
        private int _next;
        private bool _open;
        public uint Sequence = 12;
        public bool BusyOnce;
        public bool EmptyFails;
        public bool AllocationFails;
        public bool RejectFirst;
        public int Closes;
        public int Clears;
        public readonly HashSet<IntPtr> Owned = [];
        public readonly List<IntPtr> Released = [];
        public readonly List<IntPtr> Transferred = [];
        public readonly List<byte[]> Buffers = [];
        public readonly WindowsClipboardWriter Writer;

        public Fixture()
        {
            Writer = new WindowsClipboardWriter(new ClipboardWritePort(
                Open: () => _open = !BusyOnce,
                Close: () => { _open = false; Closes++; },
                Wait: _ => { BusyOnce = false; Sequence++; },
                Sequence: () => { Assert.True(_open); return Sequence; },
                Empty: () => { Assert.True(_open); Clears++; return !EmptyFails; },
                Allocate: bytes =>
                {
                    if (AllocationFails) return IntPtr.Zero;
                    Buffers.Add(bytes);
                    var token = new IntPtr(++_next);
                    Owned.Add(token);
                    return token;
                },
                Publish: (_, token) =>
                {
                    Assert.True(_open);
                    if (RejectFirst) { RejectFirst = false; return false; }
                    Assert.True(Owned.Remove(token));
                    Transferred.Add(token);
                    return true;
                },
                Free: token => { Assert.True(Owned.Remove(token)); Released.Add(token); }));
        }
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("rich")]
    [InlineData("files")]
    [InlineData("image")]
    [InlineData("empty")]
    public void A_new_copy_during_an_open_retry_prevents_any_modification(string kind)
    {
        var f = new Fixture { BusyOnce = true };
        var written = kind switch
        {
            "plain" => f.Writer.SetText("sample", 12),
            "rich" => f.Writer.SetRich("sample", "<b>sample</b>", "rtf", 12),
            "files" => f.Writer.SetFiles(["test.txt"], 12),
            "image" => f.Writer.SetImage(OnePixel, 12),
            _ => f.Writer.Clear(12),
        };
        Assert.False(written);
        Assert.Equal(1, f.Closes);
        Assert.Equal(0, f.Clears);
        Assert.Empty(f.Owned);
        Assert.Empty(f.Transferred);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failed_clear_or_publication_releases_the_untransferred_allocation(bool clear)
    {
        var f = new Fixture { EmptyFails = clear, RejectFirst = !clear };
        Assert.False(f.Writer.SetText("sample", 12));
        Assert.Empty(f.Owned);
        Assert.Empty(f.Transferred);
        Assert.Single(f.Released);
        Assert.Equal(1, f.Closes);
    }

    [Fact]
    public void Allocation_failure_does_not_clear_the_previous_copy()
    {
        var f = new Fixture { AllocationFails = true };
        Assert.False(f.Writer.SetText("sample", 12));
        Assert.Equal(0, f.Clears);
        Assert.Equal(1, f.Closes);
    }

    [Fact]
    public void The_image_fallback_is_valid_even_if_the_first_format_was_refused()
    {
        var f = new Fixture { RejectFirst = true };
        Assert.True(f.Writer.SetImage(OnePixel, 12));
        Assert.Equal(1, f.Closes);
        Assert.Single(f.Transferred);
        Assert.Single(f.Released);
        Assert.Empty(f.Owned);
    }

    [Fact]
    public void The_file_payload_preserves_order_and_double_terminates_the_list()
    {
        var f = new Fixture();
        Assert.True(f.Writer.SetFiles(["a.txt", "目录\\b.txt"], 12));
        var bytes = Assert.Single(f.Buffers);
        Assert.Equal(20, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(1, BitConverter.ToInt32(bytes, 16));
        Assert.Equal("a.txt\0目录\\b.txt\0\0", System.Text.Encoding.Unicode.GetString(bytes, 20, bytes.Length - 20));
    }

    [Fact]
    public void Rich_formats_share_one_lock_and_transferred_blocks_are_not_freed_by_the_writer()
    {
        var f = new Fixture();
        Assert.True(f.Writer.SetRich("sample", "<b>sample</b>", "rtf", 12));
        Assert.Equal(1, f.Clears);
        Assert.Equal(1, f.Closes);
        Assert.Equal(3, f.Transferred.Count);
        Assert.Empty(f.Released);
        Assert.Empty(f.Owned);
    }

    [Fact]
    public void A_corrupt_png_is_logged_as_a_clipboard_image_failure_without_touching_the_clipboard()
    {
        // win01-F002: the decode failure used to be logged as OpenLinkFailed with
        // a fabricated ("clipboard", 3) field.
        var f = new Fixture();
        var log = new Diagnostics();
        Log.Attach(log);
        bool written;
        try
        {
            written = f.Writer.SetImage([1, 2, 3, 4], 12);
        }
        finally
        {
            Log.Detach();
        }

        Assert.False(written);
        Assert.Equal(0, f.Closes);
        Assert.Empty(f.Buffers);
        Assert.Empty(f.Transferred);
        var line = Assert.Single(log.Lines);
        Assert.Matches(@"^\S+ error ClipboardImageFailed ex=\w+Exception:", line);
        Assert.DoesNotContain("OpenLinkFailed", line, StringComparison.Ordinal);
        Assert.DoesNotContain("clipboard=", line, StringComparison.Ordinal);
    }
}
