using System.Buffers.Binary;
using System.Globalization;
using MessagePack.Formatters;

namespace MessagePack.Tests;

// sandbox/Lean proves, for every input, that models of the int32/int64/uint64 writers, readers and superlane gates
// and of the timestamp extension do the right thing. The models are hand transcriptions of MessagePackPrimitives and the element codecs, and the
// proofs say nothing about the C# itself. These tests are the link: sandbox/Lean/Vectors.lean prints what the models
// compute for every format boundary and a pseudo-random stream (vectors/*.txt, embedded here), and the real code
// must agree line for line. A change to the C# that leaves a model behind fails here; a change to a model shows up
// as a diff in the regenerated vector file.
public class LeanModelVectorTests
{
    const byte Canary = 0xA5;

    static List<string[]> Lines(string tag)
    {
        string file = tag is "TK" or "L32" or "P32" ? "LeanVectors/headers.txt"
            : tag.StartsWith("SLACK", StringComparison.Ordinal) ? "LeanVectors/slack.txt"
            : tag.EndsWith("32", StringComparison.Ordinal) ? "LeanVectors/int32.txt"
            : tag.EndsWith('T') ? "LeanVectors/timestamp.txt"
            : "LeanVectors/int64.txt";
        using var stream = typeof(LeanModelVectorTests).Assembly.GetManifestResourceStream(file)
            ?? throw new InvalidOperationException(file + " is not embedded");
        using var reader = new StreamReader(stream);
        var lines = new List<string[]>();
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && parts[0] == tag)
            {
                lines.Add(parts);
            }
        }
        Assert.NotEmpty(lines);
        return lines;
    }

    static ulong Hex(string s) => ulong.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    // the model's token for a line: the code byte, then the top len-1 bytes of the big-endian payload
    // (a qword for the 64-bit writers, a dword for int32: the hex width says which)
    static byte[] Token(string[] parts)
    {
        int len = int.Parse(parts[2], CultureInfo.InvariantCulture);
        var token = new byte[len];
        token[0] = (byte)Hex(parts[3]);
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(payload, Hex(parts[4]) << (64 - (parts[4].Length * 4)));
        payload[..(len - 1)].CopyTo(token.AsSpan(1));
        return token;
    }

    [Fact]
    public void WriteInt64()
    {
        Span<byte> buffer = stackalloc byte[MessagePackPrimitives.MaxInt64Length];
        foreach (var parts in Lines("W64"))
        {
            buffer.Fill(Canary);
            int len = MessagePackPrimitives.UnsafeWriteInt64(ref buffer[0], unchecked((long)Hex(parts[1])));
            Assert.True(buffer[..len].SequenceEqual(Token(parts)), parts[1]);
        }
    }

    [Fact]
    public void WriteUInt64()
    {
        Span<byte> buffer = stackalloc byte[MessagePackPrimitives.MaxUInt64Length];
        foreach (var parts in Lines("WU64"))
        {
            buffer.Fill(Canary);
            int len = MessagePackPrimitives.UnsafeWriteUInt64(ref buffer[0], Hex(parts[1]));
            Assert.True(buffer[..len].SequenceEqual(Token(parts)), parts[1]);
        }
    }

    [Fact]
    public void WriteInt32()
    {
        Span<byte> buffer = stackalloc byte[MessagePackPrimitives.MaxInt32Length];
        foreach (var parts in Lines("W32"))
        {
            buffer.Fill(Canary);
            int len = MessagePackPrimitives.UnsafeWriteInt32(ref buffer[0], unchecked((int)Hex(parts[1])));
            Assert.True(buffer[..len].SequenceEqual(Token(parts)), parts[1]);
        }
    }

    // the 9-byte window the model reads: the code, then the 8 bytes that follow it
    static void Window(string[] parts, Span<byte> window)
    {
        window[0] = (byte)Hex(parts[1]);
        BinaryPrimitives.WriteUInt64BigEndian(window[1..], Hex(parts[2]));
    }

    [Fact]
    public void ReadInt64()
    {
        Span<byte> window = stackalloc byte[9];
        foreach (var parts in Lines("R64"))
        {
            Window(parts, window);
            string at = parts[1] + " " + parts[2];
            var result = MessagePackPrimitives.TryReadInt64(window, out long value, out int size);
            if (parts[3] == "-")
            {
                Assert.True(result == DecodeResult.TokenMismatch, at);
                continue;
            }

            int len = int.Parse(parts[4], CultureInfo.InvariantCulture);
            Assert.True(result == DecodeResult.Success && value == unchecked((long)Hex(parts[3])) && size == len, at);

            // the same token with nothing after it takes the short-buffer switch, the reader the model's
            // specification is written after
            result = MessagePackPrimitives.TryReadInt64(window[..len], out value, out size);
            Assert.True(result == DecodeResult.Success && value == unchecked((long)Hex(parts[3])) && size == len, at);
        }
    }

    [Fact]
    public void ReadUInt64()
    {
        Span<byte> window = stackalloc byte[9];
        foreach (var parts in Lines("RU64"))
        {
            Window(parts, window);
            string at = parts[1] + " " + parts[2];
            var result = MessagePackPrimitives.TryReadUInt64(window, out ulong value, out int size);
            if (parts[3] == "-")
            {
                Assert.True(result == DecodeResult.TokenMismatch, at);
                continue;
            }

            int len = int.Parse(parts[4], CultureInfo.InvariantCulture);
            Assert.True(result == DecodeResult.Success && value == Hex(parts[3]) && size == len, at);

            result = MessagePackPrimitives.TryReadUInt64(window[..len], out value, out size);
            Assert.True(result == DecodeResult.Success && value == Hex(parts[3]) && size == len, at);
        }
    }

    [Fact]
    public void ReadInt32()
    {
        Span<byte> window = stackalloc byte[9];
        foreach (var parts in Lines("R32"))
        {
            Window(parts, window);
            string at = parts[1] + " " + parts[2];
            var result = MessagePackPrimitives.TryReadInt32(window, out int value, out int size);
            if (parts[3] == "-")
            {
                Assert.True(result == DecodeResult.TokenMismatch, at);
                continue;
            }

            int len = int.Parse(parts[4], CultureInfo.InvariantCulture);
            Assert.True(result == DecodeResult.Success && value == unchecked((int)Hex(parts[3])) && size == len, at);

            result = MessagePackPrimitives.TryReadInt32(window[..len], out value, out size);
            Assert.True(result == DecodeResult.Success && value == unchecked((int)Hex(parts[3])) && size == len, at);
        }
    }

    // The superlane theorems (fixLane_token, wideLane_token, midLane_token, wideAccept_iff, midDecode and the uint64
    // ones) say a lane's bytes are the scalar writer's tokens and a decode gate accepts what the scalar reader
    // reads. So an array's wire is its header and the model's tokens in order, whichever lanes the machine's tier
    // takes. The vector order mixes the classes; sorting by token length lines up runs long enough for every
    // superlane (fixint, int32's 3-byte mid lane, wide).
    [Fact]
    public void Int64Array()
    {
        var lines = Lines("W64");
        foreach (var order in new[] { lines, lines.OrderBy(p => p[2]).ToList(), lines.OrderByDescending(p => p[2]).ToList() })
        {
            var values = order.Select(p => unchecked((long)Hex(p[1]))).ToArray();
            var bytes = MessagePackSerializer.Serialize(values);
            Assert.Equal(order.SelectMany(Token).ToArray(), bytes[ArrayHeaderLength(values.Length)..]);
            Assert.Equal(values, MessagePackSerializer.Deserialize<long[]>(bytes));
        }
    }

    [Fact]
    public void UInt64Array()
    {
        var lines = Lines("WU64");
        foreach (var order in new[] { lines, lines.OrderBy(p => p[2]).ToList(), lines.OrderByDescending(p => p[2]).ToList() })
        {
            var values = order.Select(p => Hex(p[1])).ToArray();
            var bytes = MessagePackSerializer.Serialize(values);
            Assert.Equal(order.SelectMany(Token).ToArray(), bytes[ArrayHeaderLength(values.Length)..]);
            Assert.Equal(values, MessagePackSerializer.Deserialize<ulong[]>(bytes));
        }
    }

    [Fact]
    public void Int32Array()
    {
        var lines = Lines("W32");
        foreach (var order in new[] { lines, lines.OrderBy(p => p[2]).ToList(), lines.OrderByDescending(p => p[2]).ToList() })
        {
            var values = order.Select(p => unchecked((int)Hex(p[1]))).ToArray();
            var bytes = MessagePackSerializer.Serialize(values);
            Assert.Equal(order.SelectMany(Token).ToArray(), bytes[ArrayHeaderLength(values.Length)..]);
            Assert.Equal(values, MessagePackSerializer.Deserialize<int[]>(bytes));
        }
    }

    [Fact]
    public void WriteTimestamp()
    {
        Span<byte> buffer = stackalloc byte[15];
        foreach (var parts in Lines("WT"))
        {
            buffer.Fill(Canary);
            var value = new DateTime(unchecked((long)Hex(parts[1])), DateTimeKind.Utc);
            int len = MessagePackPrimitives.UnsafeWriteTimestamp(ref buffer[0], value);
            Assert.True(buffer[..len].SequenceEqual(Convert.FromHexString(parts[2])), parts[1]);
        }
    }

    // every token is read as the whole buffer: timestamp32/64 on the fast paths, timestamp96 on the slow one
    [Fact]
    public void ReadTimestamp()
    {
        foreach (var parts in Lines("RT"))
        {
            var token = Convert.FromHexString(parts[1]);
            var result = MessagePackPrimitives.TryReadTimestamp(token, out DateTime value, out int size);
            if (parts[2] == "-")
            {
                Assert.True(result == DecodeResult.TokenMismatch, parts[1]);
                continue;
            }

            Assert.True(
                result == DecodeResult.Success && value.Ticks == unchecked((long)Hex(parts[2]))
                    && value.Kind == DateTimeKind.Utc && size == token.Length,
                parts[1]);
        }
    }

    // Slack.lean proves that no store of a region leaves its reservation, over these constants: the longest token,
    // the slack the reservation adds, and the offset of the one store that reaches past its token run. (That the
    // stores sit where the proof says is WeaveSlackTests' job; this only keeps the numbers from drifting.)
    [Fact]
    public void ReservationConstants()
    {
        var int64 = Assert.Single(Lines("SLACK64"));
        Assert.Equal(
            new[] { MessagePackPrimitives.MaxInt64Length, WeaveSlack.Token9Vbmi512, WeaveSlack.Token9Vbmi512SecondStore },
            int64.Skip(1).Select(p => int.Parse(p, CultureInfo.InvariantCulture)));
        Assert.Equal(MessagePackPrimitives.MaxInt64Length, MessagePackPrimitives.MaxUInt64Length);

        var int32 = Assert.Single(Lines("SLACK32"));
        Assert.Equal(
            new[] { MessagePackPrimitives.MaxInt32Length, WeaveSlack.Token5Avx2, WeaveSlack.Token5Avx2LastStore },
            int32.Skip(1).Select(p => int.Parse(p, CultureInfo.InvariantCulture)));
    }

    // Tokens.lean: TryReadToken against the format, for every code. The window is the code, the four bytes after
    // it and one more (an ext32 header is six bytes).
    [Fact]
    public void ReadToken()
    {
        Span<byte> window = stackalloc byte[6];
        foreach (var parts in Lines("TK"))
        {
            window[0] = (byte)Hex(parts[1]);
            BinaryPrimitives.WriteUInt32BigEndian(window[1..], (uint)Hex(parts[2]));
            string at = parts[1] + " " + parts[2];
            var result = MessagePackPrimitives.TryReadToken(window, out long payload, out long children, out int size);
            if (parts[3] == "-")
            {
                Assert.True(result == DecodeResult.TokenMismatch && size == 0, at);
                continue;
            }

            Assert.True(
                result == DecodeResult.Success && payload == (long)Hex(parts[3]) && children == (long)Hex(parts[4])
                    && size == int.Parse(parts[5], CultureInfo.InvariantCulture),
                at);
        }
    }

    // Headers.lean, length32: a 32-bit count above int.MaxValue is a mismatch, anything else is the count.
    [Fact]
    public void Array32AndMap32Count()
    {
        Span<byte> header = stackalloc byte[5];
        foreach (var parts in Lines("L32"))
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[1..], (uint)Hex(parts[1]));

            header[0] = MessagePackCode.Array32;
            var result = MessagePackPrimitives.TryReadArrayHeader(header, out int count, out int size);
            Assert.True(parts[2] == "-" ? result == DecodeResult.TokenMismatch && size == 0
                : result == DecodeResult.Success && count == int.Parse(parts[2], CultureInfo.InvariantCulture) && size == 5, "array32 " + parts[1]);

            header[0] = MessagePackCode.Map32;
            result = MessagePackPrimitives.TryReadMapHeader(header, out count, out size);
            Assert.True(parts[2] == "-" ? result == DecodeResult.TokenMismatch && size == 0
                : result == DecodeResult.Success && count == int.Parse(parts[2], CultureInfo.InvariantCulture) && size == 5, "map32 " + parts[1]);
        }
    }

    // Headers.lean, payloadTokenSize: a bin32 / str32 header alone in the buffer. The reader asks for header plus
    // payload (InsufficientBuffer with the exact total), or refuses a total that is not an int: the size it reports
    // is never negative, which is what the retry loops over a sequence rely on.
    [Fact]
    public void Bin32AndStr32TokenSize()
    {
        Span<byte> header = stackalloc byte[5];
        foreach (var parts in Lines("P32"))
        {
            BinaryPrimitives.WriteUInt32BigEndian(header[1..], (uint)Hex(parts[1]));
            bool empty = Hex(parts[1]) == 0;

            header[0] = MessagePackCode.Bin32;
            Check(MessagePackPrimitives.TryReadBinary(header, out _, out int size), size, "bin32 ");

            header[0] = MessagePackCode.Str32;
            Check(MessagePackPrimitives.TryReadStringSpan(header, out _, out size), size, "str32 span ");
            Check(MessagePackPrimitives.TryReadString(header, out _, out size), size, "str32 ");

            void Check(DecodeResult result, int tokenSize, string what)
            {
                if (parts[2] == "-")
                {
                    Assert.True(result == DecodeResult.TokenMismatch && tokenSize == 0, what + parts[1]);
                }
                else
                {
                    Assert.True(result == (empty ? DecodeResult.Success : DecodeResult.InsufficientBuffer), what + parts[1]);
                    Assert.True(tokenSize == int.Parse(parts[2], CultureInfo.InvariantCulture), what + parts[1]);
                }
            }
        }
    }

    static int ArrayHeaderLength(int count) => count <= 15 ? 1 : count <= ushort.MaxValue ? 3 : 5;
}
