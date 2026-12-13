using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace Shiyu.Core;

/// <summary>
/// Reads the data payloads out of a server-sent events stream.
///
/// Separated from the backend so the fiddly part — chunk boundaries landing
/// mid-line, comment frames, the sentinel that ends the stream — can be tested
/// against a plain stream rather than a live endpoint.
/// </summary>
public static class ServerSentEvents
{
    /// <summary>The payload every OpenAI-compatible endpoint closes its stream with.</summary>
    public const string Done = "[DONE]";

    public static async IAsyncEnumerable<string> ReadDataAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var data = new StringBuilder();
        await foreach (var field in ReadFieldsAsync(stream, strict: false, cancellation))
        {
            if (field is not null)
            {
                data.Append(field).Append('\n');
                continue;
            }
            if (data.Length == 0) continue;
            var payload = data.ToString(0, data.Length - 1);
            data.Clear();
            if (payload == Done) yield break;
            yield return payload;
        }
    }

    // null separates events; an empty data field is a real (empty) line.
    // Chat also accepts providers that omit blank lines between complete JSON objects.
    internal static async IAsyncEnumerable<string?> ReadFieldsAsync(
        Stream stream, bool strict, [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var source = stream;
        var buffer = new byte[4096];
        var pending = new ArrayBufferWriter<byte>();
        var first = true;
        var afterCr = false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = await source.ReadAsync(buffer.AsMemory(), cancellation);
            if (count == 0) break;
            var start = 0;
            for (int i = 0; i < count; i++)
            {
                var b = buffer[i];
                if (afterCr)
                {
                    afterCr = false;
                    if (b == '\n')
                    {
                        start = i + 1;
                        continue;
                    }
                }
                if (b != '\r' && b != '\n') continue;
                cancellation.ThrowIfCancellationRequested();
                afterCr = b == '\r';
                pending.Write(buffer.AsSpan(start, i - start));
                start = i + 1;
                if (TryField(pending.WrittenSpan, first, strict, out var field)) yield return field;
                first = false;
                pending.ResetWrittenCount();
            }
            if (start < count) pending.Write(buffer.AsSpan(start, count - start));
        }

        cancellation.ThrowIfCancellationRequested();
        if (pending.WrittenCount > 0 && TryField(pending.WrittenSpan, first, strict, out var last))
            yield return last;
        yield return null; // Preserve the final event even without a trailing newline.
    }

    private static bool TryField(ReadOnlySpan<byte> line, bool first, bool strict, out string? field)
    {
        // Decode a line only after its bytes are complete. An invalid byte in
        // the next event must not erase an earlier event in the same read.
        if (first && line.StartsWith(Encoding.UTF8.Preamble)) line = line[Encoding.UTF8.Preamble.Length..];
        if (strict && !Utf8.IsValid(line))
            throw new TranslationFailedException("服务返回了无效的文字编码，未收到完整结果。");

        field = null;
        if (line.IsEmpty) return true;
        if (line.SequenceEqual("data"u8)) field = string.Empty;
        else if (line.StartsWith("data:"u8))
            field = Encoding.UTF8.GetString(line[(line.StartsWith("data: "u8) ? 6 : 5)..]);
        return field is not null;
    }
}
