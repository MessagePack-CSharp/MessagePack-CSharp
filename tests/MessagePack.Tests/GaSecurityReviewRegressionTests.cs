using System.Buffers;
using System.Collections;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using MessagePack;
using SerializerFoundation;
using Xunit;
using V4 = MessagePack.MessagePackSerializer;
using V4Options = MessagePack.MessagePackSerializerOptions;

namespace MessagePack.Tests;

// Regression tests for the security review before 4.0.0 (2026-11-13). Every case was reproduced against the library
// before its fix; the numbers quoted are the ones observed then. The frame walkers' part is in
// FrameWalkerDifferentialTests (Walkers_ReachTheirResumePointWithoutVisitingTheSegmentsInFront).
public class GaSecurityReviewRegressionTests
{
    // ---- A1: keys the hash-flooding comparers do not cover ----
    // A tuple, a KeyValuePair, a Version, a user-defined struct or record hashes with its own GetHashCode, and the
    // documentation said to build that from HashCode.Combine. It is seeded per process, but keys that collide under
    // every seed can be computed: 200,000 crafted (int, int) keys had 2 distinct hash codes, and 100,000 of them
    // (1.17 MB) took 6.9 seconds to read into a Dictionary. Such a key is not the serializer's to protect; the
    // documentation says so now and names the two ways to give the collection a comparer, which are held here.

    sealed class PairComparer : IEqualityComparer<(int, int)>
    {
        public bool Equals((int, int) x, (int, int) y) => x == y;

        public int GetHashCode((int, int) pair) => pair.Item1 * 31 + pair.Item2;
    }

    [Fact]
    public void UnprotectedKey_KeepsTheComparerItIsGiven()
    {
        byte[] payload = [0x81, 0x92, 0x01, 0x02, 0x03]; // { (1, 2): 3 }

        // a member initialized with a comparer is refilled in place
        var comparer = new PairComparer();
        var holder = new GaPairHolder(comparer);
        var map = holder.Map;
        V4.Deserialize([0x91, .. payload], ref holder);
        Assert.Same(map, holder.Map);
        Assert.Same(comparer, holder.Map.Comparer);
        Assert.Equal(3, holder.Map[(1, 2)]);

        // the collection's factory, composed ahead of the default chain
        var options = new V4Options([new Formatters.DictionaryFormatterFactory<(int, int), int>(comparer), MessagePackFormatterFactory.Default]);
        var read = V4.Deserialize<Dictionary<(int, int), int>>(payload, options)!;
        Assert.Same(comparer, read.Comparer);
        Assert.Equal(3, read[(1, 2)]);

        // without either, the key's own GetHashCode: nothing of the serializer's
        Assert.Same(EqualityComparer<(int, int)>.Default, V4.Deserialize<Dictionary<(int, int), int>>(payload)!.Comparer);
    }

    // ---- A2: the typeless name cache asked ConcurrentDictionary for its Count on every miss ----
    // AllowedTypes takes any assembly suffix on a registered name, so one 18 KB message of 1024 spellings of one allowed
    // type fills the cache. From then on a spelling that is not in it (a legitimate writer's whose type had not been
    // read yet) took the miss path on every value, and that path called Count, which takes every lock of the table:
    // 103 ns a read became 14,773 ns, and 8 threads reading went from 85,000,000 reads a second to 62,000. The entries
    // are counted next to the table now. What is pinned here is the count: it follows the table exactly, and the
    // table stops at its cap under a concurrent flood.

    static byte[] TypelessPayload(string typeName)
    {
        var name = Encoding.UTF8.GetBytes(typeName);
        var body = new List<byte> { 0xD9, checked((byte)name.Length) }; // str8
        body.AddRange(name);
        body.Add(0x80); // the value: an empty map
        var payload = new List<byte> { 0xC7, checked((byte)body.Count), 0x64 }; // ext8, code 100
        payload.AddRange(body);
        return [.. payload];
    }

    [Fact]
    public void TypelessNameCache_CountsItsOwnEntries_AndStopsAtItsCap()
    {
        const int cap = 1024;
        var options = new V4Options(new MessagePackFormatterResolver(
            MessagePackFormatterFactory.Default.WithTypeless(TypelessTypeLoader.AllowedTypes(typeof(GaAllowed), typeof(GaInner)))));
        var formatter = options.Resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, object?>();
        var cache = (ICollection)formatter.GetType()
            .GetField("serializersByName", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(formatter)!;
        var counter = formatter.GetType().GetField("cachedTypeNameCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int Counted() => (int)counter.GetValue(formatter)!;
        object? Read(string typeName) => V4.Deserialize<object?>(TypelessPayload(typeName), options);
        var allowed = typeof(GaAllowed).FullName!;

        // below the cap: an entry for every spelling, and a spelling read again is not counted again
        for (var i = 0; i < 10; i++)
        {
            Assert.IsType<GaAllowed>(Read($"{allowed}, a{i}"));
        }
        Assert.IsType<GaAllowed>(Read($"{allowed}, a0"));
        Assert.Equal(10, cache.Count);
        Assert.Equal(10, Counted());

        // 8 threads, 3200 spellings: the table never holds more than the cap, whatever the interleaving
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, thread =>
        {
            for (var i = 0; i < 400; i++)
            {
                Assert.IsType<GaAllowed>(Read($"{allowed}, t{thread}x{i}"));
            }
        });
        Assert.InRange(cache.Count, cap - 8, cap);
        Assert.Equal(cache.Count, Counted());

        // a miss that finds the count over the cap for a moment (another thread giving its slot back) caches nothing,
        // so the flood may stop a few entries short; on one thread the remaining slots fill, and then no more
        for (var i = 0; i < 16; i++)
        {
            Assert.IsType<GaAllowed>(Read($"{allowed}, late{i}"));
        }
        Assert.Equal(cap, cache.Count);
        Assert.Equal(cap, Counted());

        // full: a spelling that is not in it reads as before, through the loader, and nothing moves
        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<GaInner>(Read(typeof(GaInner).AssemblyQualifiedName!));
        }
        Assert.Equal(cap, cache.Count);
        Assert.Equal(cap, Counted());
    }

    // ---- A4: List<primitive> / List<enum> populate set the count before the codec read ----
    // SetCount re-exposes what the backing array still holds past the old Count (Clear and RemoveRange leave value-type
    // elements in place). The codec overwrites every element when it succeeds, but a read that failed part way left
    // the caller's list at the declared count over its earlier contents: a pooled object's List<long> showed the eight
    // values of the previous message again after `98 c1`. ListFormatter has always cleared the grown range.

    static byte[] ArrayWhoseFirstElementIsNoValue(int count)
    {
        var payload = new byte[3 + count];
        payload[0] = 0xDC; // array16
        payload[1] = (byte)(count >> 8);
        payload[2] = (byte)count;
        payload[3] = 0xC1; // never a value
        return payload;
    }

    static void FailedPopulateShowsNoEarlierElement<T>(Func<int, T> earlier)
        where T : struct
    {
        // emptied with Clear
        var list = new List<T>();
        for (var i = 0; i < 16; i++)
        {
            list.Add(earlier(i));
        }
        list.Clear();
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize(ArrayWhoseFirstElementIsNoValue(16), ref list));
        Assert.All(list, element => Assert.Equal(default, element));

        // shortened with RemoveRange: the two elements still in the list are the caller's, what was removed is not
        list = new List<T>();
        for (var i = 0; i < 8; i++)
        {
            list.Add(earlier(i));
        }
        list.RemoveRange(2, 6);
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize(ArrayWhoseFirstElementIsNoValue(8), ref list));
        Assert.All(list.Skip(2), element => Assert.Equal(default, element));
    }

    [Fact]
    public void PrimitiveList_FailedPopulate_ShowsNothingOfWhatTheListHeldBefore()
    {
        FailedPopulateShowsNoEarlierElement(i => (sbyte)(i + 1));
        FailedPopulateShowsNoEarlierElement(i => (short)(0x5E00 + i));
        FailedPopulateShowsNoEarlierElement(i => (ushort)(0x5E00 + i));
        FailedPopulateShowsNoEarlierElement(i => 0x5EC2E700 + i);
        FailedPopulateShowsNoEarlierElement(i => 0x5EC2E700u + (uint)i);
        FailedPopulateShowsNoEarlierElement(i => 4111111111111100L + i);
        FailedPopulateShowsNoEarlierElement(i => 4111111111111100UL + (ulong)i);
        FailedPopulateShowsNoEarlierElement(i => 1.5f + i);
        FailedPopulateShowsNoEarlierElement(i => 1.5 + i);
        FailedPopulateShowsNoEarlierElement(_ => true);
        FailedPopulateShowsNoEarlierElement(i => (GaByteColor)(i + 1));
        FailedPopulateShowsNoEarlierElement(i => (GaIntColor)(i + 1));
        FailedPopulateShowsNoEarlierElement(i => (GaLongColor)(i + 1));
    }

    [Fact]
    public void PrimitiveList_FailedPopulate_ThroughAPooledObject()
    {
        var pooled = new GaPooled { Id = 7 };
        pooled.Accounts.AddRange(Enumerable.Range(0, 8).Select(i => 4111111111111100L + i));
        pooled.Kinds.AddRange(Enumerable.Repeat(GaIntColor.Blue, 8));
        pooled.Id = 0; // the object's reset before it is used again
        pooled.Accounts.Clear();
        pooled.Kinds.Clear();

        // [3, [c1 ...], [c1 ...]]: both lists are declared with 8 elements, the first of them is no value
        byte[] payload = [0x93, 0x03, 0x98, 0xC1, 0, 0, 0, 0, 0, 0, 0, 0x98, 0xC1, 0, 0, 0, 0, 0, 0, 0];
        Assert.Throws<MessagePackSerializationException>(() => V4.Deserialize(payload, ref pooled));
        Assert.All(pooled.Accounts, account => Assert.Equal(0L, account));
        Assert.All(pooled.Kinds, kind => Assert.Equal(default, kind));
    }

    [Fact]
    public void PrimitiveList_Populate_ReadsAsBefore()
    {
        // a list that grows, one that shrinks, one of the same length, and a new one
        var grows = new List<int> { 7 };
        V4.Deserialize([0x93, 1, 2, 3], ref grows);
        Assert.Equal([1, 2, 3], grows);

        var shrinks = new List<int> { 7, 8, 9, 10 };
        V4.Deserialize([0x92, 1, 2], ref shrinks);
        Assert.Equal([1, 2], shrinks);

        var cleared = new List<long> { 7, 8, 9 };
        cleared.Clear();
        V4.Deserialize([0x93, 1, 2, 3], ref cleared);
        Assert.Equal([1L, 2L, 3L], cleared);

        var kinds = new List<GaIntColor> { GaIntColor.Blue };
        V4.Deserialize([0x92, 1, 2], ref kinds);
        Assert.Equal([GaIntColor.Red, GaIntColor.Blue], kinds);

        Assert.Equal([1, 2, 3], V4.Deserialize<List<int>>([0x93, 1, 2, 3]));
        Assert.Equal(grows, V4.Deserialize<List<int>>(V4.Serialize(grows)));
    }

    // ---- A6: the message and element streams handed refused data back as if nobody had looked at it ----
    // A caller that catches the exception and enumerates again is how a stream skips a message it cannot use, and on an
    // open pipe it worked: the scan path consumes the message whose parse throws. The completed-reader path did not
    // (`01 a161 05` read as int: the 05 came out of an open pipe and never out of a closed one, 194,000 exceptions a
    // second), and bytes the stream refuses before it has a boundary (no MessagePack, a message over the cap, a stream
    // that ends inside one) were handed back unexamined, so the next read returned them at once (`01 c1` on an idle
    // pipe: 214,000 exceptions a second).

    static async Task<(List<T> Values, int Exceptions)> EnumerateAgainAfterEachException<T>(PipeReader reader, int attempts)
    {
        var values = new List<T>();
        var exceptions = 0;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                await foreach (var value in V4.DeserializeMessagesAsync<T>(reader))
                {
                    values.Add(value);
                }
                break;
            }
            catch (MessagePackSerializationException)
            {
                exceptions++;
            }
        }
        return (values, exceptions);
    }

    [Theory]
    [InlineData(false)] // one segment: the span core
    [InlineData(true)] // a segment per byte: the sequence core
    public async Task MessageStream_CompletedReader_ConsumesTheMessageWhoseParseThrows(bool segmented)
    {
        byte[] bytes = [0x01, 0xA1, 0x61, 0x05]; // 1, "a", 5 read as int
        var reader = PipeReader.Create(segmented ? OneBytePerSegment(bytes) : new ReadOnlySequence<byte>(bytes));
        var (values, exceptions) = await EnumerateAgainAfterEachException<int>(reader, attempts: 5);
        Assert.Equal([1, 5], values);
        Assert.Equal(1, exceptions);

        // the same bytes out of a pipe that is still open, where it always worked
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(bytes);
        var open = new List<int>();
        var enumerator = V4.DeserializeMessagesAsync<int>(pipe.Reader).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        open.Add(enumerator.Current);
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        enumerator = V4.DeserializeMessagesAsync<int>(pipe.Reader).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        open.Add(enumerator.Current);
        await enumerator.DisposeAsync();
        Assert.Equal(values, open);
    }

    [Fact]
    public async Task MessageStream_BytesThatAreNoMessage_AreExamined_SoTheNextReadWaitsForNewData()
    {
        var pipe = new Pipe();
        var reader = new RecordingPipeReader(pipe.Reader);
        await pipe.Writer.WriteAsync(new byte[] { 0x01, 0xC1 }); // 1, then the code that is never used

        var enumerator = V4.DeserializeMessagesAsync<int>(reader).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(1, enumerator.Current);
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        Assert.Equal(1, reader.ConsumedBytes); // the 1 that was yielded, not the byte that was refused
        Assert.True(reader.ExaminedEverything);

        // enumerating again waits for the pipe instead of throwing on the same byte at once
        enumerator = V4.DeserializeMessagesAsync<int>(reader).GetAsyncEnumerator();
        var next = enumerator.MoveNextAsync();
        Assert.False(next.IsCompleted);
        await pipe.Writer.WriteAsync(new byte[] { 0x05 });
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () => await next); // the byte is still there, and still no message
        await enumerator.DisposeAsync();
        Assert.True(reader.ExaminedEverything);
    }

    [Fact]
    public async Task MessageStream_ConsumerThatLeaves_GetsTheRestBackUnexamined()
    {
        var pipe = new Pipe();
        var reader = new RecordingPipeReader(pipe.Reader);
        await pipe.Writer.WriteAsync(new byte[] { 0x01, 0x02, 0x03 });

        await foreach (var value in V4.DeserializeMessagesAsync<int>(reader))
        {
            Assert.Equal(1, value);
            break;
        }
        Assert.Equal(1, reader.ConsumedBytes);
        Assert.False(reader.ExaminedEverything); // the next reader is given 02 03 at once

        var enumerator = V4.DeserializeMessagesAsync<int>(reader).GetAsyncEnumerator();
        var next = enumerator.MoveNextAsync();
        Assert.True(next.IsCompleted);
        Assert.True(await next);
        Assert.Equal(2, enumerator.Current);
        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task MessageStream_OverTheCap_IsExamined()
    {
        var pipe = new Pipe();
        var reader = new RecordingPipeReader(pipe.Reader);
        // 1, then a bin32 that claims 1 MiB against a 1 KiB cap
        await pipe.Writer.WriteAsync(new byte[] { 0x01, 0xC6, 0x00, 0x10, 0x00, 0x00, 0xFF });
        var options = V4Options.Default with { MaxBufferedMessageSize = 1024 };

        var enumerator = V4.DeserializeMessagesAsync<object?>(reader, options).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        Assert.Equal(1, reader.ConsumedBytes);
        Assert.True(reader.ExaminedEverything);
    }

    [Fact]
    public async Task MessageStream_OverASeekableStream_HandsTheRefusedBytesBackToIt()
    {
        // the Stream overload reads through a pipe of its own and gives a seekable stream what it did not consume;
        // that holds for bytes the message stream examined and refused, too
        var stream = new NonExposableMemoryStream([0x01, 0xC1, 0x05]);
        var values = new List<int>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var value in V4.DeserializeMessagesAsync<int>(stream))
            {
                values.Add(value);
            }
        });
        Assert.Equal([1], values);
        Assert.Equal(1, stream.Position);
    }

    // what the README promises for a message stream: a complete message that does not read as T is consumed, and
    // the enumeration after the exception goes on behind it, over a seekable Stream as over a PipeReader
    [Fact]
    public async Task MessageStream_OverASeekableStream_GoesOnBehindTheMessageWhoseParseThrows()
    {
        var stream = new NonExposableMemoryStream([0x01, 0xA1, 0x61, 0x05]); // 1, "a", 5 read as int
        var values = new List<int>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var value in V4.DeserializeMessagesAsync<int>(stream))
            {
                values.Add(value);
            }
        });
        Assert.Equal([1], values);
        Assert.Equal(3, stream.Position);

        await foreach (var value in V4.DeserializeMessagesAsync<int>(stream))
        {
            values.Add(value);
        }
        Assert.Equal([1, 5], values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElementStream_CompletedReader_ConsumesTheElementWhoseParseThrows(bool segmented)
    {
        byte[] bytes = [0x93, 0x01, 0xA1, 0x61, 0x05, 0x07]; // [1, "a", 5] read as int[], then a 7 that is not the array's
        var pipe = new Pipe();
        if (segmented)
        {
            foreach (var value in bytes)
            {
                pipe.Writer.GetSpan(4096)[0] = value;
                pipe.Writer.Advance(1);
            }
            await pipe.Writer.FlushAsync();
        }
        else
        {
            await pipe.Writer.WriteAsync(bytes);
        }
        await pipe.Writer.CompleteAsync();

        var values = new List<int>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var value in V4.DeserializeElementsAsync<int>(pipe.Reader))
            {
                values.Add(value);
            }
        });
        Assert.Equal([1], values);
        // what the scan path leaves behind on an open pipe: the failed element is gone, what follows it is not
        Assert.True(pipe.Reader.TryRead(out var rest));
        Assert.Equal(new byte[] { 0x05, 0x07 }, rest.Buffer.ToArray());
        pipe.Reader.AdvanceTo(rest.Buffer.End);
    }

    // On a completed reader examining changes nothing, every read returns at once there, so what the stream refuses
    // is consumed: through the end of the message when that is known, to the end of the data when it is not (nothing
    // can follow that would make those bytes a message). `01 93` and a closed pipe was 142,000 exceptions a second for
    // a caller that enumerated again after each one.

    [Theory]
    [InlineData("0193", new[] { 1 })] // the stream ends inside an array
    [InlineData("01C105", new[] { 1 })] // bytes that are no MessagePack: nothing behind them can be found either
    [InlineData("01A16105C1", new[] { 1, 5 })] // a message of another type is consumed alone, the bytes that are no message with all that is left
    [InlineData("C1", new int[0])]
    public async Task MessageStream_CompletedReader_ConsumesWhatItRefuses_AndTheNextEnumerationEnds(string hex, int[] expected)
    {
        foreach (var segmented in new[] { false, true })
        {
            var bytes = Convert.FromHexString(hex);
            var reader = PipeReader.Create(segmented ? OneBytePerSegment(bytes) : new ReadOnlySequence<byte>(bytes));
            var (values, exceptions) = await EnumerateAgainAfterEachException<int>(reader, attempts: 10);
            Assert.Equal(expected, values);
            Assert.InRange(exceptions, 1, 2); // one for each thing refused, and then the enumeration ends
            var rest = await reader.ReadAsync();
            Assert.True(rest.IsCompleted);
            Assert.True(rest.Buffer.IsEmpty);
            reader.AdvanceTo(rest.Buffer.End);
        }
    }

    [Fact]
    public async Task MessageStream_CompletedReader_OverTheCap_ConsumesTheMessageAlone()
    {
        // the data is over the cap as a whole, so the completed reader is read through the boundary scan: 1, a bin of
        // 5 bytes (7 with its header, the cap is 4), 2
        var options = V4Options.Default with { MaxBufferedMessageSize = 4 };
        byte[] bytes = [0x01, 0xC4, 0x05, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0x02];
        var values = new List<int>();
        var exceptions = 0;
        var reader = PipeReader.Create(new ReadOnlySequence<byte>(bytes));
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await foreach (var value in V4.DeserializeMessagesAsync<int>(reader, options))
                {
                    values.Add(value);
                }
                break;
            }
            catch (MessagePackSerializationException)
            {
                exceptions++;
            }
        }
        Assert.Equal([1, 2], values);
        Assert.Equal(1, exceptions);

        // and bytes that are no message on that path: consumed to the end
        reader = PipeReader.Create(new ReadOnlySequence<byte>([0x01, 0x02, 0x03, 0x04, 0x05, 0xC1, 0x06]));
        values.Clear();
        exceptions = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await foreach (var value in V4.DeserializeMessagesAsync<int>(reader, options))
                {
                    values.Add(value);
                }
                break;
            }
            catch (MessagePackSerializationException)
            {
                exceptions++;
            }
        }
        Assert.Equal([1, 2, 3, 4, 5], values);
        Assert.Equal(1, exceptions);
    }

    [Fact]
    public async Task MessageStream_OverASeekableStream_ThatEndsInsideAMessage_ConsumesItsEnd()
    {
        // the pipe over the stream has seen its end when the last message turns out to be cut short: a completed
        // reader, so the cut-short bytes are consumed and not handed back, and the next enumeration finds nothing
        var stream = new NonExposableMemoryStream([0x01, 0x93, 0x02]);
        var values = new List<int>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var value in V4.DeserializeMessagesAsync<int>(stream))
            {
                values.Add(value);
            }
        });
        Assert.Equal([1], values);
        Assert.Equal(3, stream.Position);
        await foreach (var value in V4.DeserializeMessagesAsync<int>(stream))
        {
            values.Add(value);
        }
        Assert.Equal([1], values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ElementStream_CompletedReader_ConsumesWhatItRefuses(bool segmented)
    {
        byte[] bytes = [0x93, 0x01, 0xC1, 0x05, 0x07]; // [1, <no MessagePack>, 5], 7
        var reader = PipeReader.Create(segmented ? OneBytePerSegment(bytes) : new ReadOnlySequence<byte>(bytes));
        var values = new List<int>();
        await Assert.ThrowsAsync<MessagePackSerializationException>(async () =>
        {
            await foreach (var value in V4.DeserializeElementsAsync<int>(reader))
            {
                values.Add(value);
            }
        });
        Assert.Equal([1], values);
        // where the array ends cannot be known behind bytes that are no element: all of it is consumed
        var rest = await reader.ReadAsync();
        Assert.True(rest.IsCompleted);
        Assert.True(rest.Buffer.IsEmpty);
        reader.AdvanceTo(rest.Buffer.End);
    }

    static ReadOnlySequence<byte> OneBytePerSegment(byte[] bytes)
    {
        var first = new GaSegment(bytes.AsMemory(0, 1), 0);
        var last = first;
        for (var i = 1; i < bytes.Length; i++)
        {
            last = last.Append(bytes.AsMemory(i, 1));
        }
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    sealed class GaSegment : ReadOnlySequenceSegment<byte>
    {
        public GaSegment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public GaSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new GaSegment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    // a MemoryStream whose buffer cannot be taken, so the async entries read it through a pipe like any other stream
    sealed class NonExposableMemoryStream(byte[] bytes) : MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: false);

    // what the last AdvanceTo said about the last buffer handed out
    sealed class RecordingPipeReader(PipeReader inner) : PipeReader
    {
        ReadOnlySequence<byte> buffer;

        public long ConsumedBytes { get; private set; }

        public bool ExaminedEverything { get; private set; }

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.ReadAsync(cancellationToken);
            buffer = result.Buffer;
            return result;
        }

        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result))
            {
                return false;
            }
            buffer = result.Buffer;
            return true;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            ConsumedBytes = buffer.Slice(buffer.Start, consumed).Length;
            ExaminedEverything = buffer.Slice(buffer.Start, examined).Length == buffer.Length;
            inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }
}

// internal: GeneratorReflectionParitySweepTests sweeps the visible annotated types, and spells the bytes as JSON for
// its message before it compares them, which a map keyed by a tuple cannot be
[MessagePackObject]
internal partial class GaPairHolder
{
    public GaPairHolder()
        : this(null)
    {
    }

    public GaPairHolder(IEqualityComparer<(int, int)>? comparer)
    {
        Map = new Dictionary<(int, int), int>(comparer);
    }

    [Key(0)]
    public Dictionary<(int, int), int> Map { get; set; }
}

public enum GaByteColor : byte
{
    Red = 1,
    Blue = 2,
}

public enum GaIntColor
{
    Red = 1,
    Blue = 2,
}

public enum GaLongColor : long
{
    Red = 1,
    Blue = 2,
}

[MessagePackObject]
public partial class GaPooled
{
    [Key(0)]
    public int Id { get; set; }

    [Key(1)]
    public List<long> Accounts { get; set; } = new();

    [Key(2)]
    public List<GaIntColor> Kinds { get; set; } = new();
}

public class GaAllowed
{
    public int X { get; set; }
}

public class GaInner
{
    public int Y { get; set; }
}
