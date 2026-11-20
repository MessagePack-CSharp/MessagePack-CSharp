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
}

public class GaAllowed
{
    public int X { get; set; }
}

public class GaInner
{
    public int Y { get; set; }
}
