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
// before its fix; the numbers quoted are the ones observed then. The frame walkers' part is in Lz4FrameTests /
// ZstandardFrameTests (BoundaryWalk_ReachesItsResumePointWithoutVisitingTheSegmentsInFront).
public class GaSecurityReviewRegressionTests
{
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
