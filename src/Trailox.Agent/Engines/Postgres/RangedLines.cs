using System.Buffers;
using System.Runtime.CompilerServices;

namespace Trailox.Agent.Engines.Postgres;

/// <summary>
/// A line of a file or blob read in ranges (<see cref="RangedLines"/>): where it starts, its size without its newline,
/// and its bytes, or (<paramref name="Overlong"/>) only its first ones when it is past the longest kept.
/// </summary>
/// <param name="Bytes">Read before the next line is asked for: the buffer they are in is used again.</param>
internal readonly record struct RangedLine(ReadOnlyMemory<byte> Bytes, long Offset, long Size, bool Overlong);

/// <summary>The lines of a file or blob that Azure keeps, read in ranges: the server log download's files, and a storage account's blobs.</summary>
internal static class RangedLines
{
    /// <summary>
    /// The lines from <paramref name="offset"/>, read in ranges of <paramref name="rangeBytes"/> until one comes short
    /// (the end); past 0, the first (partial) line is left out, and every newline ends a line, an empty one too. A line
    /// longer than a range is carried across ranges in one growing buffer, and only each new range is searched for its
    /// newline, so a long line costs its length, not its length times its ranges. One past
    /// <paramref name="maxLineBytes"/> is passed over to its newline as it comes, never held whole: only its first
    /// <paramref name="headBytes"/> are given (<see cref="RangedLine.Overlong"/>). What follows the last newline is the
    /// last line.
    /// </summary>
    /// <param name="read">Up to that many bytes from that offset: fewer at the end.</param>
    public static async IAsyncEnumerable<RangedLine> ReadAsync(Func<long, int, CancellationToken, Task<byte[]>> read, long offset,
        int rangeBytes, int maxLineBytes, int headBytes, [EnumeratorCancellation] CancellationToken ct)
    {
        var carried = new ArrayBufferWriter<byte>();
        byte[]? passed = null;   // the start of a line past the longest kept, while the rest of it is passed over
        var lineStart = offset;
        var skip = offset > 0;
        while (true)
        {
            var chunk = await read(offset, rangeBytes, ct);
            var chunkStart = offset;
            offset += chunk.Length;
            var start = 0;
            for (var nl = Array.IndexOf(chunk, (byte)'\n'); nl >= 0; nl = Array.IndexOf(chunk, (byte)'\n', start))
            {
                if (!skip)
                {
                    yield return Ended(carried, passed, chunk.AsMemory(start, nl - start), lineStart, chunkStart + nl, maxLineBytes, headBytes);
                }
                skip = false;
                passed = null;
                carried.ResetWrittenCount();
                start = nl + 1;
                lineStart = chunkStart + start;
            }
            var rest = chunk.AsMemory(start);
            if (skip || passed != null || rest.IsEmpty)
            {
                // The partial first line, or a line past the longest kept: nothing more of it is kept.
            }
            else if (carried.WrittenCount + rest.Length > maxLineBytes)
            {
                passed = Head(carried, rest, headBytes);
                carried.ResetWrittenCount();
            }
            else
            {
                carried.Write(rest.Span);
            }
            if (chunk.Length < rangeBytes)
            {
                if (!skip && (passed != null || carried.WrittenCount > 0))
                {
                    yield return Ended(carried, passed, ReadOnlyMemory<byte>.Empty, lineStart, offset, maxLineBytes, headBytes);
                }
                yield break;
            }
        }
    }

    /// <summary>
    /// The line from <paramref name="lineStart"/> to <paramref name="end"/> that is what was carried and then
    /// <paramref name="tail"/>: whole, or only its start when it is past the longest kept (already, as
    /// <paramref name="passed"/>, or with <paramref name="tail"/>).
    /// </summary>
    private static RangedLine Ended(ArrayBufferWriter<byte> carried, byte[]? passed, ReadOnlyMemory<byte> tail, long lineStart, long end,
        int maxLineBytes, int headBytes) =>
        passed != null || carried.WrittenCount + tail.Length > maxLineBytes
            ? new RangedLine(passed ?? Head(carried, tail, headBytes), lineStart, end - lineStart, Overlong: true)
            : new RangedLine(Whole(carried, tail), lineStart, end - lineStart, Overlong: false);

    /// <summary>The line that is what was carried and then <paramref name="tail"/>.</summary>
    private static ReadOnlyMemory<byte> Whole(ArrayBufferWriter<byte> carried, ReadOnlyMemory<byte> tail)
    {
        if (carried.WrittenCount == 0)
        {
            return tail;
        }
        if (!tail.IsEmpty)
        {
            // Not an empty write: on a full buffer it would double it.
            carried.Write(tail.Span);
        }
        return carried.WrittenMemory;
    }

    /// <summary>The first <paramref name="headBytes"/>, at most, of the line that is what was carried and then <paramref name="next"/>.</summary>
    private static byte[] Head(ArrayBufferWriter<byte> carried, ReadOnlyMemory<byte> next, int headBytes)
    {
        var head = new byte[Math.Min(headBytes, carried.WrittenCount + next.Length)];
        var fromCarried = Math.Min(head.Length, carried.WrittenCount);
        carried.WrittenSpan[..fromCarried].CopyTo(head);
        next.Span[..(head.Length - fromCarried)].CopyTo(head.AsSpan(fromCarried));
        return head;
    }
}
