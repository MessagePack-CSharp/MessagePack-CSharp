extern alias V3;
using V3::MessagePack.Resolvers;
using SerializerFoundation;
using System.Buffers;
using MessagePack.Formatters;
using Oracle = V3::MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

public class StringInterningFormatterTests
{
    // fresh factory per options: each test owns its intern set, so reference assertions are deterministic
    static MessagePackSerializerOptions CreateOptions() => new(new MessagePackFormatterResolver(
        [new StringInterningFormatterFactory(), MessagePackFormatterFactory.Default]));

    // the oracle is the v3 formatter this implementation mirrors
    static V3::MessagePack.MessagePackSerializerOptions OracleOptions() =>
        V3::MessagePack.MessagePackSerializerOptions.Standard.WithResolver(
            CompositeResolver.Create(
                [new V3::MessagePack.Formatters.StringInterningFormatter()],
                [StandardResolver.Instance]));

    sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    static ReadOnlySequence<byte> Split(byte[] data, int chunkSize)
    {
        if (data.Length <= chunkSize)
        {
            return new ReadOnlySequence<byte>(data);
        }
        var first = new Segment(data.AsMemory(0, chunkSize));
        var last = first;
        for (int i = chunkSize; i < data.Length; i += chunkSize)
        {
            last = last.Append(data.AsMemory(i, Math.Min(chunkSize, data.Length - i)));
        }
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("こんにちは世界")]
    public void Bytes_MatchNonInterningAndV3Oracle(string? value)
    {
        var options = CreateOptions();
        var ours = MessagePackSerializer.Serialize(value, options);

        // interning changes nothing on the wire
        Assert.Equal(MessagePackSerializer.Serialize(value), ours);
        Assert.Equal(Oracle.Serialize(value, OracleOptions()), ours);

        Assert.Equal(value, MessagePackSerializer.Deserialize<string?>(ours, options));
        Assert.Equal(value, Oracle.Deserialize<string>(ours, OracleOptions()));
    }

    [Fact]
    public void RepeatedStrings_ShareOneInstance()
    {
        var options = CreateOptions();
        var payload = MessagePackSerializer.Serialize(new[] { "abc", "abc", "xyz" }, options);

        // within one payload
        var array = MessagePackSerializer.Deserialize<string[]>(payload, options)!;
        Assert.Same(array[0], array[1]);
        Assert.NotEqual(array[0], array[2]);

        // and across payloads through the same options
        var again = MessagePackSerializer.Deserialize<string[]>(payload, options)!;
        Assert.Same(array[0], again[0]);
        Assert.Same(array[2], again[2]);
    }

    [Fact]
    public void NilReadsAsNull_EmptyReadsAsTheEmptyInstance()
    {
        var options = CreateOptions();
        Assert.Null(MessagePackSerializer.Deserialize<string?>(new byte[] { 0xc0 }, options));
        Assert.Same(string.Empty, MessagePackSerializer.Deserialize<string?>(new byte[] { 0xa0 }, options));
    }

    [Fact]
    public void LargeString_StillInterns()
    {
        var options = CreateOptions();
        var value = string.Concat(Enumerable.Repeat("0123456789", 1000)); // str16, 10000 UTF-8 bytes
        var payload = MessagePackSerializer.Serialize(value, options);

        var first = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        var second = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        Assert.Equal(value, first);
        Assert.Same(first, second);
    }

    [Fact]
    public void SplitSequence_StitchesAndSharesTheSetAcrossEntryPoints()
    {
        var options = CreateOptions();
        var value = "straddling string payload こんにちは";
        var payload = MessagePackSerializer.Serialize(value, options);

        var fromSequence = MessagePackSerializer.Deserialize<string?>(Split(payload, 3), options)!;
        Assert.Equal(value, fromSequence);

        // the factory shares one intern set, so the contiguous entry point returns the same instance
        var fromArray = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        Assert.Same(fromSequence, fromArray);
    }

    [Fact]
    public void FactoryInstance_IsThePoolsSharingScope()
    {
        var shared = new StringInterningFormatterFactory();
        var optionsA = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [shared, MessagePackFormatterFactory.Default]));
        var optionsB = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [shared, MessagePackFormatterFactory.Default]));

        // one factory in two resolvers interns into the same pool
        var payload = MessagePackSerializer.Serialize("crossResolver", optionsA);
        var fromA = MessagePackSerializer.Deserialize<string?>(payload, optionsA)!;
        var fromB = MessagePackSerializer.Deserialize<string?>(payload, optionsB)!;
        Assert.Same(fromA, fromB);

        // and a factory of its own is a pool of its own
        var fromOther = MessagePackSerializer.Deserialize<string?>(payload, CreateOptions())!;
        Assert.Equal(fromA, fromOther);
        Assert.NotSame(fromA, fromOther);
    }

    [Fact]
    public void Clear_EmptiesThePool_AndInterningResumes()
    {
        var factory = new StringInterningFormatterFactory();
        var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(
            [factory, MessagePackFormatterFactory.Default]));
        var payload = MessagePackSerializer.Serialize("cleared", options);

        var before = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        Assert.Same(before, MessagePackSerializer.Deserialize<string?>(payload, options));

        factory.Clear();

        // the formatters the resolver already cached see the emptied pool: a new instance, shared from then on
        var after = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        Assert.Equal(before, after);
        Assert.NotSame(before, after);
        Assert.Same(after, MessagePackSerializer.Deserialize<string?>(payload, options));
    }

    [Fact]
    public void MalformedUtf8_DecodesAsTheDefaultReaderDoes_AndIsStablePerPayload()
    {
        var options = CreateOptions();
        byte[] payload = [0xa3, (byte)'a', 0xff, (byte)'b']; // fixstr 3 with a byte no UTF-8 sequence contains

        var first = MessagePackSerializer.Deserialize<string?>(payload, options)!;
        Assert.Equal(MessagePackSerializer.Deserialize<string?>(payload), first);
        Assert.Same(first, MessagePackSerializer.Deserialize<string?>(payload, options));
    }
}

public class StringInternPoolTests
{
    static byte[] Utf8(string value) => System.Text.Encoding.UTF8.GetBytes(value);

    [Fact]
    public void Intern_ReturnsOneInstancePerDistinctBytes()
    {
        var pool = new StringInternPool();

        var first = pool.Intern(Utf8("こんにちは"));
        Assert.Equal("こんにちは", first);
        Assert.Same(first, pool.Intern(Utf8("こんにちは")));
        Assert.NotSame(first, pool.Intern(Utf8("こんにちわ")));
        Assert.Equal(2, pool.Count);
    }

    [Fact]
    public void Growth_KeepsEveryEntryReachable()
    {
        var pool = new StringInternPool();

        // far past the initial table, through many resizes
        var interned = new string[5000];
        for (int i = 0; i < interned.Length; i++)
        {
            interned[i] = pool.Intern(Utf8("key" + i));
            Assert.Equal("key" + i, interned[i]);
        }
        Assert.Equal(interned.Length, pool.Count);

        for (int i = 0; i < interned.Length; i++)
        {
            Assert.Same(interned[i], pool.Intern(Utf8("key" + i)));
        }
        Assert.Equal(interned.Length, pool.Count);
    }

    [Fact]
    public void Clear_DropsTheEntries()
    {
        var pool = new StringInternPool();
        var keys = Enumerable.Range(0, 100).Select(i => Utf8("key" + i)).ToArray();
        var before = keys.Select(key => pool.Intern(key)).ToArray();

        pool.Clear();
        Assert.Equal(0, pool.Count);

        for (int i = 0; i < keys.Length; i++)
        {
            var after = pool.Intern(keys[i]);
            Assert.Equal(before[i], after);
            Assert.NotSame(before[i], after);
            Assert.Same(after, pool.Intern(keys[i]));
        }
        Assert.Equal(keys.Length, pool.Count);
    }

    [Fact]
    public void ConcurrentIntern_AgreesOnOneInstancePerString()
    {
        // every thread interns the same keys while the table grows under them: readers are lock-free, so a lookup
        // races both the in-place adds and the resizes, and all of them must still end on one instance per key
        const int KeyCount = 2000;
        var keys = Enumerable.Range(0, KeyCount).Select(i => Utf8("concurrent" + i)).ToArray();

        for (int round = 0; round < 20; round++)
        {
            var pool = new StringInternPool();
            var threadCount = Math.Max(4, Environment.ProcessorCount);
            var results = new string[threadCount][];
            using var start = new Barrier(threadCount);

            var threads = Enumerable.Range(0, threadCount).Select(t => new Thread(() =>
            {
                var mine = new string[KeyCount];
                start.SignalAndWait();
                for (int i = 0; i < KeyCount; i++)
                {
                    var index = (i + t * 37) % KeyCount; // each thread meets the keys in its own order
                    mine[index] = pool.Intern(keys[index]);
                }
                results[t] = mine;
            })).ToArray();

            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            Assert.Equal(KeyCount, pool.Count);
            for (int i = 0; i < KeyCount; i++)
            {
                Assert.Equal("concurrent" + i, results[0][i]);
                for (int t = 1; t < threadCount; t++)
                {
                    Assert.Same(results[0][i], results[t][i]);
                }
            }
        }
    }

    [Fact]
    public void ClearDuringIntern_NeverServesAWrongString()
    {
        var pool = new StringInternPool();
        var keys = Enumerable.Range(0, 500).Select(i => Utf8("racing" + i)).ToArray();
        using var stop = new CancellationTokenSource();

        var clearer = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                pool.Clear();
            }
        });
        clearer.Start();
        try
        {
            for (int round = 0; round < 200; round++)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    Assert.Equal("racing" + i, pool.Intern(keys[i]));
                }
            }
        }
        finally
        {
            stop.Cancel();
            clearer.Join();
        }
    }
}
