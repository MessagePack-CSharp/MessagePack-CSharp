// MsgPack104: PersonFormatter is a hand-written test fixture; the direct primitive calls are the exact shape under test.
#pragma warning disable MsgPack104

extern alias V3;
using SerializerFoundation;
using System.Buffers.Binary;
using MessagePack;
using MessagePack.Formatters;
using Xunit;
using Oracle = V3::MessagePack.MessagePackSerializer;
using static MessagePack.MessagePackPrimitives;

namespace MessagePack.Tests;

public class CollectionAndObjectTests
{
    static int[] MakeInts(int count, string distribution)
    {
        var rand = new Random(42);
        var values = new int[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = distribution switch
            {
                "small" => rand.Next(-32, 128),
                "large" => rand.Next(2) == 0 ? rand.Next(65536, int.MaxValue) : rand.Next(int.MinValue, -32768),
                "mid" => rand.Next(2) == 0 ? rand.Next(256, 65536) : rand.Next(-32768, -128), // every token 3 bytes, both codes
                "index" => i % 13 == 0 ? 41 : rand.Next(256, 9000), // an index buffer with a marker: mid runs shorter than 16
                _ => rand.Next(8) switch
                {
                    0 => rand.Next(0, 128),
                    1 => rand.Next(-32, 0),
                    2 => rand.Next(128, 256),
                    3 => rand.Next(-128, -32),
                    4 => rand.Next(256, 65536),
                    5 => rand.Next(-32768, -128),
                    6 => rand.Next(65536, int.MaxValue),
                    _ => rand.Next(int.MinValue, -32768),
                },
            };
        }
        return values;
    }

    // SIMD chunk boundaries: 0/1/15/16/17/31/32/33/63/64/65/100/1000, every distribution.
    // "mixed" exercises the scalar-chunk fallback inside the SIMD loop; "mid" and "index" the
    // 3-byte-token superlane, whole and in runs shorter than its 16-element probe.
    [Theory]
    [InlineData("small")]
    [InlineData("mixed")]
    [InlineData("large")]
    [InlineData("mid")]
    [InlineData("index")]
    public void Int32Array_AllSizes_MatchOracleAndRoundtrip(string distribution)
    {
        foreach (var count in (int[])[0, 1, 15, 16, 17, 31, 32, 33, 63, 64, 65, 100, 1000, 100_000])
        {
            var value = MakeInts(count, distribution);
            var ours = MessagePackSerializer.Serialize(value);
            var oracle = Oracle.Serialize(value);
            Assert.True(ours.AsSpan().SequenceEqual(oracle), $"bytes mismatch count={count} dist={distribution}");
            Assert.Equal(value, MessagePackSerializer.Deserialize<int[]>(ours));
            Assert.Equal(value, Oracle.Deserialize<int[]>(ours));
            Assert.Equal(value, MessagePackSerializer.Deserialize<int[]>(oracle));
        }
    }

    [Fact]
    public void Int32Array_SimdChunkEdges()
    {
        // a fixint run (both ends of the range included) that turns non-fixint exactly at every offset within a
        // 16-lane chunk; the breakers include the values just past each end of the fixint range, so a gate widened by
        // one on either side fails here
        foreach (var breaker in (int[])[100_000, 128, -33])
        {
            for (int breakAt = 0; breakAt < 48; breakAt++)
            {
                var value = new int[48];
                for (int i = 0; i < value.Length; i++) value[i] = (i % 3) switch { 0 => 127, 1 => -32, _ => i % 100 }; // fixint range
                value[breakAt] = breaker; // force a non-fixint lane
                var ours = MessagePackSerializer.Serialize(value);
                Assert.Equal(Oracle.Serialize(value), ours);
                Assert.Equal(value, MessagePackSerializer.Deserialize<int[]>(ours));
            }
        }
    }

    [Fact]
    public void Int32Array_WideChunkEdges()
    {
        // the wide-superlane mirror of SimdChunkEdges: an all-wide run (5-byte tokens,
        // alternating int32/uint32 so both code bytes appear) broken by one narrow value
        // at every offset, plus boundary values around the wide thresholds
        for (int breakAt = 0; breakAt < 48; breakAt++)
        {
            var value = new int[48];
            for (int i = 0; i < value.Length; i++) value[i] = (i % 2 == 0) ? 100_000 + i : -100_000 - i;
            value[breakAt] = 7; // force a narrow lane
            var ours = MessagePackSerializer.Serialize(value);
            Assert.Equal(Oracle.Serialize(value), ours);
            Assert.Equal(value, MessagePackSerializer.Deserialize<int[]>(ours));
        }

        // deserialize wide-superlane gates: a uint32 token above int.MaxValue inside an
        // otherwise all-wide run must still throw (falls to the scalar reader), and
        // non-minimal int32 encodings of small values must still decode
        {
            var bytes = new byte[3 + 16 * 5];
            bytes[0] = 0xdc; bytes[1] = 0; bytes[2] = 16; // array16 header, 16 elements
            for (int t = 0; t < 16; t++)
            {
                bytes[3 + t * 5] = 0xce; // uint32
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(3 + t * 5 + 1), 100_000);
            }
            var wide = MessagePackSerializer.Deserialize<int[]>(bytes)!;
            Assert.All(wide, v => Assert.Equal(100_000, v));

            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(3 + 7 * 5 + 1), 0x8000_0000); // > int.MaxValue
            Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<int[]>(bytes));

            for (int t = 0; t < 16; t++)
            {
                bytes[3 + t * 5] = 0xd2; // non-minimal int32 holding a small value
                BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(3 + t * 5 + 1), t - 8);
            }
            Assert.Equal(Oracle.Deserialize<int[]>(bytes), MessagePackSerializer.Deserialize<int[]>(bytes));
        }

        // threshold values: wide starts strictly outside [-32768, 65535]
        var edges = new int[16]
        {
            -32769, 65536, int.MinValue, int.MaxValue,
            -32769, 65536, -40000, 70000,
            int.MinValue, int.MaxValue, -32769, 65536,
            -100, 65535, -32768, 0, // last quad narrow: kills the wide superlane
        };
        Assert.Equal(Oracle.Serialize(edges), MessagePackSerializer.Serialize(edges));
        for (int j = 0; j < 12; j++) edges[12 + j % 4] = -32769; // now all wide
        Assert.Equal(Oracle.Serialize(edges), MessagePackSerializer.Serialize(edges));
        Assert.Equal(edges, MessagePackSerializer.Deserialize<int[]>(MessagePackSerializer.Serialize(edges)));
    }

    [Fact]
    public void Int32Array_MidChunkEdges()
    {
        // the mid-superlane mirror of WideChunkEdges: a run of 3-byte tokens (uint16 and int16
        // class interleaved, so both code bytes appear) broken at every offset by one value of
        // each other class and by the values just past each end of the two mid ranges
        foreach (var breaker in (int[])[7, -5, 200, -100, 100_000, -100_000, 255, 65536, -128, -32769])
        {
            for (int breakAt = 0; breakAt < 48; breakAt++)
            {
                var value = new int[48];
                for (int i = 0; i < value.Length; i++) value[i] = (i % 3) switch { 0 => 256 + i, 1 => -129 - i, _ => 65535 - i };
                value[breakAt] = breaker;
                var ours = MessagePackSerializer.Serialize(value);
                Assert.Equal(Oracle.Serialize(value), ours);
                Assert.Equal(value, MessagePackSerializer.Deserialize<int[]>(ours));
            }
        }

        // threshold values: mid is exactly [256, 65535] and [-32768, -129]
        {
            int[] edges =
            [
                256, 65535, -129, -32768,
                257, 65534, -130, -32767,
                32767, 32768, -129, 256,
                65535, -32768, 256, -129,
            ];
            var ours = MessagePackSerializer.Serialize(edges);
            Assert.Equal(3 + 16 * 3, ours.Length); // array16 header and sixteen 3-byte tokens
            Assert.Equal(Oracle.Serialize(edges), ours);
            Assert.Equal(edges, MessagePackSerializer.Deserialize<int[]>(ours));

            // one sign only, in both halves of the 16
            foreach (var sign in (int[])[1, -1])
            {
                var run = new int[40];
                for (int i = 0; i < run.Length; i++) run[i] = sign * (1000 + i * 700);
                var bytes = MessagePackSerializer.Serialize(run);
                Assert.Equal(Oracle.Serialize(run), bytes);
                Assert.Equal(run, MessagePackSerializer.Deserialize<int[]>(bytes));
            }
        }

        // deserialize gate: non-minimal tokens inside a mid run read as the scalar reader reads
        // them - an int16 token sign-extends whatever it holds (positive payloads too), a uint16
        // token never does (payloads with the top bit set stay positive)
        {
            var bytes = new byte[3 + 32 * 3];
            bytes[0] = 0xdc; bytes[1] = 0; bytes[2] = 32; // array16 header, 32 elements
            var expected = new int[32];
            for (int t = 0; t < 32; t++)
            {
                ushort payload = (t % 4) switch
                {
                    0 => (ushort)(t * 3),          // small: not minimal as a 3-byte token
                    1 => (ushort)(0x8000 + t),     // top bit set
                    2 => (ushort)(0xff00 + t),     // -256 + t as an int16
                    _ => (ushort)(0x7f00 + t),
                };
                bool int16 = (t / 4) % 2 == 0;
                bytes[3 + t * 3] = int16 ? (byte)0xd1 : (byte)0xcd;
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(3 + t * 3 + 1), payload);
                expected[t] = int16 ? (short)payload : payload;
            }
            Assert.Equal(expected, MessagePackSerializer.Deserialize<int[]>(bytes));
            Assert.Equal(expected, Oracle.Deserialize<int[]>(bytes));

            // a token of another class anywhere in the window sends it to the scalar reader
            for (int t = 0; t < 32; t++)
            {
                var broken = (byte[])bytes.Clone();
                broken[3 + t * 3] = 0xc0; // nil where an int is expected
                Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<int[]>(broken));
            }
        }
    }

    sealed class Chunk : System.Buffers.ReadOnlySequenceSegment<byte>
    {
        public Chunk(ReadOnlyMemory<byte> memory) => Memory = memory;
        public Chunk Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Chunk(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(64)]
    public void Int32Array_SequenceSegmentBoundaries_Roundtrip(int chunkSize)
    {
        // the SIMD deserialize loop needs 16 contiguous bytes; short windows at segment
        // boundaries must fall to the scalar chunk (which stitches) and then RESUME SIMD
        foreach (var distribution in (string[])["small", "mixed", "large", "mid", "index"])
        {
            var expected = MakeInts(1000, distribution);
            var bytes = MessagePackSerializer.Serialize(expected);

            var first = new Chunk(bytes.AsMemory(0, Math.Min(chunkSize, bytes.Length)));
            var last = first;
            for (int i = chunkSize; i < bytes.Length; i += chunkSize)
            {
                last = last.Append(bytes.AsMemory(i, Math.Min(chunkSize, bytes.Length - i)));
            }
            var seq = new System.Buffers.ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);

            Assert.Equal(expected, MessagePackSerializer.Deserialize<int[]>(seq));
        }
    }

    [Fact]
    public void NullArraysAndLists()
    {
        Assert.Equal(Oracle.Serialize<int[]?>(null), MessagePackSerializer.Serialize<int[]?>(null));
        Assert.Null(MessagePackSerializer.Deserialize<int[]?>(MessagePackSerializer.Serialize<int[]?>(null)));
    }

    // The specialized int shapes (Int32List/Memory/ReadOnlyMemory/ArraySegment) share the
    // Int32ElementCodec SIMD core with int[]; the same chunk-boundary sizes and value
    // distributions must hold for every shape.
    [Theory]
    [InlineData("small")]
    [InlineData("mixed")]
    [InlineData("large")]
    [InlineData("mid")]
    [InlineData("index")]
    public void Int32Shapes_AllSizes_MatchOracleAndRoundtrip(string distribution)
    {
        foreach (var count in (int[])[0, 1, 15, 16, 17, 31, 32, 33, 63, 64, 65, 100, 1000])
        {
            var value = MakeInts(count, distribution);

            var list = new List<int>(value);
            var listBytes = MessagePackSerializer.Serialize(list);
            Assert.True(listBytes.AsSpan().SequenceEqual(Oracle.Serialize(list)), $"List bytes mismatch count={count} dist={distribution}");
            Assert.Equal(list, MessagePackSerializer.Deserialize<List<int>>(listBytes));

            var memory = new Memory<int>(value);
            var memoryBytes = MessagePackSerializer.Serialize(memory);
            Assert.True(memoryBytes.AsSpan().SequenceEqual(Oracle.Serialize(memory)), $"Memory bytes mismatch count={count} dist={distribution}");
            Assert.Equal(value, MessagePackSerializer.Deserialize<Memory<int>>(memoryBytes).ToArray());

            var readOnlyMemory = new ReadOnlyMemory<int>(value);
            var romBytes = MessagePackSerializer.Serialize(readOnlyMemory);
            Assert.True(romBytes.AsSpan().SequenceEqual(Oracle.Serialize(readOnlyMemory)), $"ReadOnlyMemory bytes mismatch count={count} dist={distribution}");
            Assert.Equal(value, MessagePackSerializer.Deserialize<ReadOnlyMemory<int>>(romBytes).ToArray());

            var segment = new ArraySegment<int>(value);
            var segmentBytes = MessagePackSerializer.Serialize(segment);
            Assert.True(segmentBytes.AsSpan().SequenceEqual(Oracle.Serialize(segment)), $"ArraySegment bytes mismatch count={count} dist={distribution}");
            Assert.Equal(value.AsEnumerable(), MessagePackSerializer.Deserialize<ArraySegment<int>>(segmentBytes));
        }

        // sliced views: only the window serializes, and offsets hit the SIMD core unaligned
        var backing = MakeInts(64, distribution);
        var window = backing.AsSpan(3, 33).ToArray();
        var slicedSegment = new ArraySegment<int>(backing, 3, 33);
        Assert.Equal(Oracle.Serialize(slicedSegment), MessagePackSerializer.Serialize(slicedSegment));
        Assert.Equal(window.AsEnumerable(), MessagePackSerializer.Deserialize<ArraySegment<int>>(MessagePackSerializer.Serialize(slicedSegment)));
        Assert.Equal(
            MessagePackSerializer.Serialize(window),
            MessagePackSerializer.Serialize(backing.AsMemory(3, 33)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(64)]
    public void Int32List_SequenceSegmentBoundaries_Roundtrip(int chunkSize)
    {
        // List deserialize goes through SetCount + the shared SIMD read core: short
        // windows at segment boundaries must fall to the scalar reader and resume SIMD
        foreach (var distribution in (string[])["small", "mixed", "large", "mid", "index"])
        {
            var expected = MakeInts(1000, distribution);
            var bytes = MessagePackSerializer.Serialize(expected);

            var first = new Chunk(bytes.AsMemory(0, Math.Min(chunkSize, bytes.Length)));
            var last = first;
            for (int i = chunkSize; i < bytes.Length; i += chunkSize)
            {
                last = last.Append(bytes.AsMemory(i, Math.Min(chunkSize, bytes.Length - i)));
            }
            var seq = new System.Buffers.ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);

            Assert.Equal(expected, MessagePackSerializer.Deserialize<List<int>>(seq));
        }
    }

    [Fact]
    public void Int32Shapes_ResolveToTheSpecializedFormatters()
    {
        // a registration typo would silently fall through to the generic tier and still
        // pass the wire tests — pin the resolved formatter types instead
        var resolver = new MessagePackFormatterResolver(MessagePackFormatterFactory.Default);
        Assert.IsType<MessagePack.Formatters.PrimitiveArrayFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int, Int32ElementCodec>>(
            resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int[]>());
        Assert.IsType<MessagePack.Formatters.PrimitiveListFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int, Int32ElementCodec>>(
            resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, List<int>>());
        // Memory/ReadOnlyMemory/ArraySegment have no v3 public names: the internal shape
        // templates are registered directly (visible here via InternalsVisibleTo)
        Assert.IsType<MessagePack.Formatters.PrimitiveMemoryFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int, MessagePack.Formatters.Int32ElementCodec>>(
            resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, Memory<int>>());
        Assert.IsType<MessagePack.Formatters.PrimitiveReadOnlyMemoryFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int, MessagePack.Formatters.Int32ElementCodec>>(
            resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, ReadOnlyMemory<int>>());
        Assert.IsType<MessagePack.Formatters.PrimitiveArraySegmentFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, int, MessagePack.Formatters.Int32ElementCodec>>(
            resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, ArraySegment<int>>());
    }

    [Fact]
    public void Int32List_Populate_ReusesInstance()
    {
        var expected = MakeInts(100, "mixed");
        var bytes = MessagePackSerializer.Serialize(expected);

        // grow
        var list = new List<int> { 1, 2, 3 };
        var before = list;
        MessagePackSerializer.Deserialize(bytes, ref list);
        Assert.Same(before, list);
        Assert.Equal(expected, list);

        // shrink
        MessagePackSerializer.Deserialize(MessagePackSerializer.Serialize(new[] { 5 }), ref list);
        Assert.Same(before, list);
        Assert.Equal([5], list);
    }

    [Fact]
    public void GenericCollections_MatchOracleAndRoundtrip()
    {
        var list = new List<int> { 1, -1, 128, -129, 70000, int.MaxValue };
        Assert.Equal(Oracle.Serialize(list), MessagePackSerializer.Serialize(list));
        Assert.Equal(list, MessagePackSerializer.Deserialize<List<int>>(MessagePackSerializer.Serialize(list)));

        var strings = new[] { "a", "こんにちは", "", "longer string value here" };
        Assert.Equal(Oracle.Serialize(strings), MessagePackSerializer.Serialize(strings));
        Assert.Equal(strings, MessagePackSerializer.Deserialize<string[]>(MessagePackSerializer.Serialize(strings)));

        var dict = new Dictionary<string, int> { ["one"] = 1, ["two"] = 2, ["big"] = 100000, ["neg"] = -50 };
        Assert.Equal(Oracle.Serialize(dict), MessagePackSerializer.Serialize(dict));
        Assert.Equal(dict, MessagePackSerializer.Deserialize<Dictionary<string, int>>(MessagePackSerializer.Serialize(dict)));

        var longs = new long[] { 0, -1, long.MaxValue, long.MinValue, 5_000_000_000L };
        Assert.Equal(Oracle.Serialize(longs), MessagePackSerializer.Serialize(longs));
        Assert.Equal(longs, MessagePackSerializer.Deserialize<long[]>(MessagePackSerializer.Serialize(longs)));

        int? nullable = 42;
        int? nothing = null;
        Assert.Equal(Oracle.Serialize(nullable), MessagePackSerializer.Serialize(nullable));
        Assert.Equal(Oracle.Serialize(nothing), MessagePackSerializer.Serialize(nothing));
        Assert.Equal(nullable, MessagePackSerializer.Deserialize<int?>(MessagePackSerializer.Serialize(nullable)));
        Assert.Null(MessagePackSerializer.Deserialize<int?>(MessagePackSerializer.Serialize(nothing)));
    }

    [Fact]
    public void Enums_MatchOracleAndRoundtrip()
    {
        // byte-backed: 255 crosses the fixint→uint8 format edge
        foreach (var v in new[] { ByteEnum.Small, ByteEnum.Edge, ByteEnum.Max })
        {
            Assert.Equal(Oracle.Serialize(v), MessagePackSerializer.Serialize(v));
            Assert.Equal(v, MessagePackSerializer.Deserialize<ByteEnum>(MessagePackSerializer.Serialize(v)));
        }

        // int-backed: negative values take the signed writer's int8/int16/int32 ladder
        foreach (var v in new[] { IntEnum.Negative, IntEnum.Zero, IntEnum.Big })
        {
            Assert.Equal(Oracle.Serialize(v), MessagePackSerializer.Serialize(v));
            Assert.Equal(v, MessagePackSerializer.Deserialize<IntEnum>(MessagePackSerializer.Serialize(v)));
        }

        // long-backed: value beyond int range
        Assert.Equal(Oracle.Serialize(LongEnum.Huge), MessagePackSerializer.Serialize(LongEnum.Huge));
        Assert.Equal(LongEnum.Huge, MessagePackSerializer.Deserialize<LongEnum>(MessagePackSerializer.Serialize(LongEnum.Huge)));

        // nullable and collection composition resolve through the same factory chain
        ByteEnum? some = ByteEnum.Edge;
        ByteEnum? none = null;
        Assert.Equal(Oracle.Serialize(some), MessagePackSerializer.Serialize(some));
        Assert.Equal(Oracle.Serialize(none), MessagePackSerializer.Serialize(none));
        Assert.Equal(some, MessagePackSerializer.Deserialize<ByteEnum?>(MessagePackSerializer.Serialize(some)));
        Assert.Null(MessagePackSerializer.Deserialize<ByteEnum?>(MessagePackSerializer.Serialize(none)));

        var list = new List<IntEnum> { IntEnum.Negative, IntEnum.Zero, IntEnum.Big };
        Assert.Equal(Oracle.Serialize(list), MessagePackSerializer.Serialize(list));
        Assert.Equal(list, MessagePackSerializer.Deserialize<List<IntEnum>>(MessagePackSerializer.Serialize(list)));
    }

    public enum ByteEnum : byte { Small = 3, Edge = 128, Max = 255 }
    public enum IntEnum { Negative = -70000, Zero = 0, Big = 1_000_000 }
    public enum LongEnum : long { Huge = 5_000_000_000L }

    [Fact]
    public void FactoryChainConstructor_ExactChainSemantics()
    {
        // the shared default options round-trip over the default chain
        var byDefault = MessagePackSerializerOptions.Default;
        Assert.Equal(42, MessagePackSerializer.Deserialize<int>(MessagePackSerializer.Serialize(42, byDefault), byDefault));

        // explicit chain including defaults works end to end
        var explicitChain = new MessagePackSerializerOptions(new MessagePackFormatterResolver([BuiltInFormatterFactory.Instance, GenericFormatterFactory.Instance]));
        var list = new List<int> { 1, 2, 3 };
        Assert.Equal(list, MessagePackSerializer.Deserialize<List<int>>(MessagePackSerializer.Serialize(list, explicitChain), explicitChain));

        // the chain is EXACT: primitives only, so List<string> resolves to Missing
        // (List<int> no longer probes this — it became a BuiltIn specialized formatter)
        var primitivesOnly = new MessagePackSerializerOptions(new MessagePackFormatterResolver([BuiltInFormatterFactory.Instance]));
        Assert.Equal(7, MessagePackSerializer.Deserialize<int>(MessagePackSerializer.Serialize(7, primitivesOnly), primitivesOnly));
        Assert.Throws<InvalidOperationException>(() => MessagePackSerializer.Serialize(new List<string> { "1" }, primitivesOnly));
    }

    [Fact]
    public void Poco_MatchOracleAndRoundtrip()
    {
        SourceGeneratedFormatterFactory.Instance.Register(typeof(Person), new PersonFormatterFactory());

        var person = new Person { Id = 12345, Name = "山岡士郎", Score = 98.5 };
        var ours = MessagePackSerializer.Serialize(person);
        var oracle = Oracle.Serialize(person);
        Assert.Equal(oracle, ours);
        var back = MessagePackSerializer.Deserialize<Person>(ours);
        Assert.Equal(person.Id, back.Id);
        Assert.Equal(person.Name, back.Name);
        Assert.Equal(person.Score, back.Score);
        var fromOracle = Oracle.Deserialize<Person>(ours);
        Assert.Equal(person.Name, fromOracle.Name);
    }

    [Fact]
    public void Array_Populate_ReusesOnExactLengthOnly()
    {
        var bytes = MessagePackSerializer.Serialize(new[] { "x", "yy" });

        // length match: same instance, elements overwritten
        var target = new[] { "a", "b" };
        var original = target;
        MessagePackSerializer.Deserialize(bytes, ref target);
        Assert.Same(original, target);
        Assert.Equal(new[] { "x", "yy" }, target);

        // length mismatch: fresh exact-size array
        var mismatched = new[] { "a" };
        var before = mismatched;
        MessagePackSerializer.Deserialize(bytes, ref mismatched);
        Assert.NotSame(before, mismatched);
        Assert.Equal(new[] { "x", "yy" }, mismatched);
    }

    [Fact]
    public void List_Populate_ReusesInstance_GrowsAndShrinks()
    {
        var bytes = MessagePackSerializer.Serialize(new List<string> { "x", "yy" });

        // reuse: same instance, shorter incoming grows to payload size
        var target = new List<string> { "a" };
        var original = target;
        MessagePackSerializer.Deserialize(bytes, ref target);
        Assert.Same(original, target);
        Assert.Equal(["x", "yy"], target);

        // longer incoming shrinks to payload size
        var longer = new List<string> { "a", "b", "c" };
        MessagePackSerializer.Deserialize(bytes, ref longer);
        Assert.Equal(["x", "yy"], longer);

        // null incoming: fresh list
        List<string>? fresh = null;
        MessagePackSerializer.Deserialize(bytes, ref fresh);
        Assert.Equal(["x", "yy"], fresh);
    }

    [Fact]
    public void Array_CovariantInstance_SerializeAccepts_PopulateReplaces()
    {
        SourceGeneratedFormatterFactory.Instance.Register(typeof(Person), new PersonFormatterFactory());

        // Serialize reads elements with plain loads (deliberately NO AsSpan, which would
        // throw here): a U[] behind a T[] must serialize byte-identically to the oracle
        Person[] covariant = new DerivedPerson[] { new() { Id = 1, Name = "n", Score = 2.5 } };
        var bytes = MessagePackSerializer.Serialize(covariant);
        Assert.Equal(Oracle.Serialize(covariant), bytes);

        // Populate into a length-matching covariant array: the DerivedPerson[] cannot hold the Person elements being
        // read, so it is replaced by a fresh Person[] (it used to leak AsSpan's ArrayTypeMismatchException; the
        // initializer `object[] Tags = new string[n]` made that reachable from a plain Deserialize)
        Person[] target = new DerivedPerson[1];
        var original = target;
        MessagePackSerializer.Deserialize(bytes, ref target);
        Assert.NotSame(original, target);
        Assert.Equal(typeof(Person[]), target.GetType());
        Assert.Equal(1, target[0].Id);
    }
}

[V3::MessagePack.MessagePackObject]
public class Person
{
    [V3::MessagePack.Key(0)] public int Id { get; set; }
    [V3::MessagePack.Key(1)] public string? Name { get; set; }
    [V3::MessagePack.Key(2)] public double Score { get; set; }
}

public class DerivedPerson : Person { }


public sealed class PersonFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Person>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Person value)
    {
        buffer.WriteFixArrayHeader(3);
        buffer.WriteInt32(value.Id);
        buffer.WriteString(value.Name);
        buffer.WriteDouble(value.Score);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Person value)
    {
        var count = buffer.ReadArrayHeader(ref state);

        if (value == null)
        {
            value = new Person();
        }

        for (int i = 0; i < count; i++)
        {
            switch (i)
            {
                case 0:
                    value.Id = buffer.ReadInt32();
                    break;
                case 1:
                    value.Name = buffer.ReadString();
                    break;
                case 2:
                    value.Score = buffer.ReadDouble();
                    break;
                default:
                    break;
            }
        }
    }
}

public sealed partial class PersonFormatterFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        return new PersonFormatter<TWriteBuffer, TReadBuffer>();
    }
}