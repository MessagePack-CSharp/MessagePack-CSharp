using MessagePack;

namespace MessagePack.Tests.NetFx;

// The intern pool is the library's own table keyed by the UTF-8 bytes of the payload, so the netstandard2.0 build
// has the same factory, with the same surface, as every other target (it needs nothing of the BCL collections,
// whose netstandard2.0 HashSet<T> could not hand back a canonical instance).
public class DownlevelStringInterningTests
{
    static readonly StringInterningFormatterFactory Factory = new();

    static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
        MessagePackFormatterFactory.Combine(Factory, MessagePackFormatterFactory.Default)));

    [Fact]
    public void RepeatedStrings_ShareOneInstance()
    {
        var source = new[] { "column", "column", "other", "", "日本語の列" };
        var back = MessagePackSerializer.Deserialize<string[]>(MessagePackSerializer.Serialize(source, Options), Options)!;

        Assert.Equal(source, back);
        Assert.Same(back[0], back[1]);
        Assert.NotSame(back[0], back[2]);
        Assert.Same(string.Empty, back[3]);

        // the pool lives in the factory, so a later message shares the instance too
        var again = MessagePackSerializer.Deserialize<string>(MessagePackSerializer.Serialize("column", Options), Options);
        Assert.Same(back[0], again);
        var wide = MessagePackSerializer.Deserialize<string>(MessagePackSerializer.Serialize("日本語の列", Options), Options);
        Assert.Same(back[4], wide);

        // and nil stays null
        Assert.Null(MessagePackSerializer.Deserialize<string>(new byte[] { 0xC0 }, Options));

        // Clear empties the pool: a new instance, shared from then on
        Factory.Clear();
        var afterClear = MessagePackSerializer.Deserialize<string>(MessagePackSerializer.Serialize("column", Options), Options);
        Assert.Equal("column", afterClear);
        Assert.NotSame(back[0], afterClear);
        Assert.Same(afterClear, MessagePackSerializer.Deserialize<string>(MessagePackSerializer.Serialize("column", Options), Options));
    }
}
