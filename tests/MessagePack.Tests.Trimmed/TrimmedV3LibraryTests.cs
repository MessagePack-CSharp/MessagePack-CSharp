using MessagePack;
using V3Library;

namespace MessagePack.Tests.Trimmed;

// MessagePack.Tests.Trimmed.V3Library is compiled against MessagePack.Annotations 3.1.8 and never saw the source
// generator, so the reflection formatters serve it from its attributes. Those bind to the 4.x shim: the attributes v4
// kept are forwarded to MessagePack, and v3's [Union] lives in the shim itself, which keeps the attribute's getters
// through its ILLink.Descriptors.xml. Without them the attribute no longer read as a union case and the hierarchy was
// written as nil, without an error.
public class TrimmedV3LibraryTests
{
    [Fact]
    public void ForwardedAttributes()
    {
        var bytes = Trimmed.Serialize(new V3Dto { Id = 1, Name = "a", Inner = new V3Inner { Value = 1.5 }, NotSerialized = 9 }, Chains.Default);
        byte[] expected =
        [
            0x93, 0x01, 0xa1, 0x61,
            0x81, 0xa5, (byte)'V', (byte)'a', (byte)'l', (byte)'u', (byte)'e', 0xcb, 0x3f, 0xf8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        ];
        Assert.Equal(expected, bytes);
        var back = Trimmed.Deserialize<V3Dto>(bytes, Chains.Default);
        Assert.Equal(1, back.Id);
        Assert.Equal("a", back.Name);
        Assert.Equal(1.5, back.Inner!.Value);
        Assert.Equal(0, back.NotSerialized);
    }

    [Fact]
    public void SerializationConstructor()
    {
        var bytes = Trimmed.Serialize(new V3Immutable(2, "b"), Chains.Default);
        Assert.Equal(new byte[] { 0x92, 0x02, 0xa1, 0x62 }, bytes);
        var back = Trimmed.Deserialize<V3Immutable>(bytes, Chains.Default);
        Assert.Equal(2, back.Id);
        Assert.Equal("b", back.Label);
    }

    [Fact]
    public void V3Union()
    {
        // the case types are named only by the attributes, so their members are kept here
        Trimmed.Serialize(new V3Circle(), Chains.Default);
        Trimmed.Serialize(new V3Square(), Chains.Default);

        var bytes = Trimmed.Serialize<V3Shape>(new V3Square { Side = 2 }, Chains.Default);
        Assert.Equal(new byte[] { 0x92, 0x01, 0x91, 0xcb, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, bytes);
        var back = Assert.IsType<V3Square>(Trimmed.Deserialize<V3Shape>(bytes, Chains.Default));
        Assert.Equal(2, back.Side);
    }
}
