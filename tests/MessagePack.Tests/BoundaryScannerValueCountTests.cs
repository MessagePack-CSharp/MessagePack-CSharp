using System.Buffers;

namespace MessagePack.Tests;

// MessagePackBoundaryScanner keeps one long of values still outstanding, and every array / map header adds a count
// read off the wire. A map32 header opens up to 2^33 - 2 values for its 5 bytes, so 2^30 of them (5 GiB) reach 2^63:
// with MaxBufferedMessageSize at long.MaxValue ("buffer without a bound") nothing else stops the stream first, the
// count wraps, and the walk loses track of where the value ends. The scanner now refuses a count above 2^62, which
// no input can ever satisfy (sandbox/Lean/MessagePackProofs/Tokens.lean: span_no_wrap is why testing between spans
// is enough).
public class BoundaryScannerValueCountTests
{
    const int HeadersPerSegment = 200_000;

    // Half the way to a wrap: 2^29 map32 headers put the count just past 2^62. The 2.7 GiB sequence is the same
    // 1 MB of headers linked 2,686 times, so the test holds 1 MB.
    [Fact]
    public void RefusesACountNoInputCanSatisfy()
    {
        var chunk = new byte[HeadersPerSegment * 5];
        chunk.AsSpan().Fill(0xff);
        for (int i = 0; i < chunk.Length; i += 5)
        {
            chunk[i] = MessagePackCode.Map32; // followed by ff ff ff ff: 2^32 - 1 entries
        }

        long headers = (1L << 62) / ((1L << 33) - 3) + 2; // each header nets 2^33 - 3 (its entries twice, less itself)
        int segments = (int)(headers / HeadersPerSegment) + 1;
        var first = new Segment(chunk, 0);
        var last = first;
        for (int i = 1; i < segments; i++)
        {
            last = last.Append(chunk);
        }
        var sequence = new ReadOnlySequence<byte>(first, 0, last, chunk.Length);

        var scanner = new MessagePackBoundaryScanner();
        var exception = Assert.Throws<MessagePackSerializationException>(() => scanner.TryFindEnd(sequence));
        Assert.Contains("values", exception.Message);
    }

    // What is merely large stays a matter for the size cap: one map32 header claiming everything it can is scanned,
    // found incomplete, and reported through MinimumMessageSize.
    [Fact]
    public void LeavesALargeButPossibleCountToTheSizeCap()
    {
        var scanner = new MessagePackBoundaryScanner();
        Assert.False(scanner.TryFindEnd(new ReadOnlySequence<byte>([MessagePackCode.Map32, 0xff, 0xff, 0xff, 0xff])));
        Assert.Equal(5 + 2L * uint.MaxValue, scanner.MinimumMessageSize);

        // the single-segment path, with fixarray headers in front
        scanner = new MessagePackBoundaryScanner();
        Assert.False(scanner.TryFindEnd(new ReadOnlySequence<byte>([0x91, 0x91, MessagePackCode.Array32, 0xff, 0xff, 0xff, 0xff])));
        Assert.Equal(7 + (long)uint.MaxValue, scanner.MinimumMessageSize);
    }

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
