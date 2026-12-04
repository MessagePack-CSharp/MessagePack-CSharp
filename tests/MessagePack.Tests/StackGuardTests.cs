using V4 = MessagePack.MessagePackSerializer;

namespace MessagePack.Tests;

// MaxDepth counts levels, but the stack a level costs differs by shape and runtime (about 2.4 KB for object[] on
// .NET Framework x64), so a payload within MaxDepth could overflow a small thread stack: an uncatchable crash.
// SerializeState/DeserializeState.Enter now probe the stack as it grows. These run on a 256 KB thread with MaxDepth
// off, where every shape overflows long before any depth limit: the guard must turn that into the data error.
// A regression here crashes the test host instead of failing a test.
public class StackGuardTests
{
    const int SmallStack = 256 * 1024;
    const int Levels = 100_000;

    static readonly MessagePackSerializerOptions Unlimited = MessagePackSerializerOptions.Default with { MaxDepth = 0 };

    static Exception? RunOnSmallStack(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        }, SmallStack);
        thread.Start();
        thread.Join();
        return caught;
    }

    static byte[] NestedArrays(int levels)
    {
        var bytes = new byte[levels + 1];
        bytes.AsSpan(0, levels).Fill(0x91); // fixarray(1) per level
        bytes[levels] = 0xC0;
        return bytes;
    }

    static byte[] NestedMaps(int levels)
    {
        // {"a": {"a": ... nil}}
        var bytes = new byte[levels * 3 + 1];
        for (int i = 0; i < levels; i++)
        {
            bytes[i * 3] = 0x81;
            bytes[i * 3 + 1] = 0xA1;
            bytes[i * 3 + 2] = (byte)'a';
        }
        bytes[^1] = 0xC0;
        return bytes;
    }

    [Fact]
    public void Deserialize_ObjectArrays_ThrowsInsteadOfOverflowing()
    {
        var ex = RunOnSmallStack(() => V4.Deserialize<object>(NestedArrays(Levels), Unlimited));
        Assert.IsType<MessagePackSerializationException>(ex);
        Assert.Contains("stack", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_ObjectMaps_ThrowsInsteadOfOverflowing()
    {
        var ex = RunOnSmallStack(() => V4.Deserialize<object>(NestedMaps(Levels), Unlimited));
        Assert.IsType<MessagePackSerializationException>(ex);
    }

    [Fact]
    public void Deserialize_GeneratedType_ThrowsInsteadOfOverflowing()
    {
        var ex = RunOnSmallStack(() => V4.Deserialize<DepthNode>(NestedArrays(Levels), Unlimited));
        Assert.IsType<MessagePackSerializationException>(ex);
    }

    [Fact]
    public void Serialize_DeepGraph_ThrowsInsteadOfOverflowing()
    {
        object?[] root = [null];
        var current = root;
        for (int i = 0; i < Levels; i++)
        {
            object?[] next = [null];
            current[0] = next;
            current = next;
        }
        var ex = RunOnSmallStack(() => V4.Serialize<object>(root, Unlimited));
        Assert.IsType<MessagePackSerializationException>(ex);
    }

    [Fact]
    public void ConvertToJson_HasItsOwnDepthLimit()
    {
        // previously only Utf8JsonWriter's 1000 applied, surfacing as InvalidOperationException
        var ex = Assert.Throws<MessagePackSerializationException>(() => V4.ConvertToJson(NestedArrays(1500)));
        Assert.Contains("500", ex.Message, StringComparison.Ordinal);
        Assert.Equal(new string('[', 400) + "null" + new string(']', 400), V4.ConvertToJson(NestedArrays(400)));
    }

    [Fact]
    public void ConvertToJson_SmallStack_ThrowsInsteadOfOverflowing()
    {
        var ex = RunOnSmallStack(() => V4.ConvertToJson(NestedArrays(499)));
        Assert.True(ex is null or MessagePackSerializationException, ex?.ToString());
    }

    [Fact]
    public void WithinTheStack_DeepPayloadStillReads()
    {
        // the probe must not refuse what fits: 500 levels of object[] on a normal thread
        var back = V4.Deserialize<object>(NestedArrays(499));
        Assert.IsType<object?[]>(back);
    }

    // ---- wide types ----
    // Enter asks for stack every 16th level, which covers 16 frames of about 5 KB. A generated method holds a value
    // of every member, so a type of many or large members takes more than that a level (200 `decimal?` members: 13 KB
    // in unoptimized code), and a self-referencing one overflowed between two probes: 24 KB of payload, 120 levels,
    // default options, ended the process on a 1 MB thread (and on 256 KB, 2 MB and 4 MB threads at 600 levels, with
    // 512 KB and 1.5 MB surviving by where the probes happened to fall). Such a type asks on every level. Default
    // options here, so the depth is inside MaxDepth; a regression crashes the test host.

    public static TheoryData<int> StackSizes() => [256, 320, 384, 512, 640, 768, 1024, 1280, 1536, 2048, 4096];

    static Exception? RunOnStack(int kilobytes, Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        }, kilobytes * 1024);
        thread.Start();
        thread.Join();
        return caught;
    }

    // `levels` arrays of `width` nils and the next level, nil at the end
    static byte[] NestedRows(int levels, int width)
    {
        var bytes = new List<byte>();
        for (var level = 0; level < levels; level++)
        {
            bytes.AddRange([0xDC, (byte)((width + 1) >> 8), (byte)(width + 1)]); // array16
            for (var i = 0; i < width; i++)
            {
                bytes.Add(0xC0);
            }
        }
        bytes.Add(0xC0);
        return [.. bytes];
    }

    static void AssertThrewForStackOrFinished(Exception? ex)
    {
        if (ex is not null)
        {
            Assert.IsType<MessagePackSerializationException>(ex);
            Assert.Contains("stack", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(StackSizes))]
    public void Deserialize_WideSelfReferencingTypes_ThrowInsteadOfOverflowing(int stackKilobytes)
    {
        foreach (var levels in new[] { 120, 450 })
        {
            // the populate shape, 200 `decimal?`
            AssertThrewForStackOrFinished(RunOnStack(stackKilobytes, () => V4.Deserialize<StackWideRow>(NestedRows(levels, 200))));
            // the construction shape, 120 `decimal?` constructor parameters
            AssertThrewForStackOrFinished(RunOnStack(stackKilobytes, () => V4.Deserialize<StackWideRecord>(NestedRows(levels, 120))));
            // few members and large ones: the sizes are the runtime's to tell
            AssertThrewForStackOrFinished(RunOnStack(stackKilobytes, () => V4.Deserialize<StackWideBlocks>(NestedBlocks(levels))));
        }
        if (stackKilobytes == 256)
        {
            // 450 levels do not fit 256 KB in any tier
            Assert.NotNull(RunOnStack(stackKilobytes, () => V4.Deserialize<StackWideRow>(NestedRows(450, 200))));
        }
    }

    // [block x 8, next]: a block is an array of 64 zeros
    static byte[] NestedBlocks(int levels)
    {
        var bytes = new List<byte>();
        for (var level = 0; level < levels; level++)
        {
            bytes.Add(0x99);
            for (var block = 0; block < 8; block++)
            {
                bytes.AddRange([0xDC, 0x00, 0x40]);
                for (var i = 0; i < 64; i++)
                {
                    bytes.Add(0x00);
                }
            }
        }
        bytes.Add(0xC0);
        return [.. bytes];
    }

    [Theory]
    [MemberData(nameof(StackSizes))]
    public void Serialize_WideSelfReferencingTypes_ThrowInsteadOfOverflowing(int stackKilobytes)
    {
        StackWideMap? map = null;
        StackWideRow? row = null;
        for (var level = 0; level < 450; level++)
        {
            map = new StackWideMap { Parent = map };
            row = new StackWideRow { Parent = row };
        }
        AssertThrewForStackOrFinished(RunOnStack(stackKilobytes, () => V4.Serialize(map)));
        AssertThrewForStackOrFinished(RunOnStack(stackKilobytes, () => V4.Serialize(row)));
    }

    [Fact]
    public void WideTypes_WithinTheStack_RoundTrip()
    {
        // the probe refuses nothing that fits: 100 levels on a thread with room for them
        var ex = RunOnStack(16 * 1024, () =>
        {
            StackWideRow? row = null;
            for (var level = 0; level < 100; level++)
            {
                row = new StackWideRow { Amount0 = level, Amount199 = -level, Parent = row };
            }
            var back = V4.Deserialize<StackWideRow>(V4.Serialize(row));
            for (var level = 99; level >= 0; level--)
            {
                Assert.Equal(level, back!.Amount0);
                Assert.Equal(-level, back.Amount199);
                back = back.Parent;
            }
            Assert.Null(back);
        });
        Assert.Null(ex);
    }

    // what is emitted: the probe for a type whose members add up, nothing for an ordinary one, and a test on the
    // runtime's sizes where the declaration does not tell them
    [Fact]
    public void Generator_EmitsTheProbe_ForWideTypesOnly()
    {
        static string Generated(string source, string typeName)
        {
            var compilation = AnalyzerTestHost.CreateCompilation(source, "WideProbe");
            var parseOptions = (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)compilation.SyntaxTrees[0].Options;
            var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(
                [Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new MessagePack.SourceGenerator.Generators.MessagePackGenerator())], parseOptions: parseOptions);
            var result = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _, CancellationToken.None).GetRunResult();
            Assert.Empty(result.Diagnostics);
            return result.GeneratedTrees.Single(t => t.FilePath.Contains(typeName, StringComparison.Ordinal)).ToString();
        }

        var members = string.Join("\n", Enumerable.Range(0, 64).Select(i => $"    [Key({i})] public string? Name{i} {{ get; set; }}"));
        var wide = Generated($$"""
            using MessagePack;
            [MessagePackObject]
            public partial class Wide
            {
            {{members}}
            }
            """, "Wide");
        Assert.Equal(2, wide.Split("SourceGeneratorHelper.EnsureStack();").Length - 1); // Serialize and Deserialize

        var ordinary = Generated("""
            using System;
            using MessagePack;
            [MessagePackObject]
            public partial class Ordinary
            {
                [Key(0)] public int Id { get; set; }
                [Key(1)] public string? Name { get; set; }
                [Key(2)] public Guid Token { get; set; }
                [Key(3)] public DateTimeOffset At { get; set; }
                [Key(4)] public decimal? Amount { get; set; }
                [Key(5)] public Ordinary? Parent { get; set; }
            }
            """, "Ordinary");
        Assert.DoesNotContain("EnsureStack", ordinary, StringComparison.Ordinal);

        var sized = Generated("""
            using MessagePack;
            [MessagePackObject]
            public partial class Sized<T>
            {
                [Key(0)] public T? Value { get; set; }
                [Key(1)] public (long, long) Pair { get; set; }
                [Key(2)] public (long, long) Other { get; set; }
                [Key(3)] public Sized<T>? Parent { get; set; }
            }
            """, "Sized");
        Assert.Contains("if (8 + ", sized, StringComparison.Ordinal);
        Assert.Contains("Unsafe.SizeOf<T?>()", sized, StringComparison.Ordinal);
        Assert.Contains("2 * ", sized, StringComparison.Ordinal);
        Assert.Contains(">= 512) ", sized, StringComparison.Ordinal);
    }
}
