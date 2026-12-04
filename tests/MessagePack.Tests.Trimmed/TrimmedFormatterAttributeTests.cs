using System.Diagnostics.CodeAnalysis;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;

namespace MessagePack.Tests.Trimmed;

// Two factories and a formatter of the application's own. Each is named by one [MessagePackFormatter] below and by
// nothing else: no `new`, no DynamicDependency. The reflection formatters construct them through reflection.
public abstract class TrimColorNameFactoryBase : MessagePackFormatterFactory
{
    readonly MessagePackFormatterFactory inner;

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "the run-time tiers under trimming are the subject of this project")]
    protected TrimColorNameFactoryBase(bool ignoreCase)
    {
        inner = new GenericEnumAsStringFormatterFactory(ignoreCase);
    }

    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) => inner.CreateFormatter<TWriteBuffer, TReadBuffer>(type);

    public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType) => inner.CreateFormatter(writeBufferType, readBufferType, valueType);
}

public sealed class TrimColorNameFactory : TrimColorNameFactoryBase
{
    public TrimColorNameFactory(bool ignoreCase)
        : base(ignoreCase)
    {
    }
}

public sealed class TrimColorNameFactoryForGenericAttribute : TrimColorNameFactoryBase
{
    public TrimColorNameFactoryForGenericAttribute(bool ignoreCase)
        : base(ignoreCase)
    {
    }
}

public sealed class TrimColorNameFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TrimColor>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    readonly EnumAsStringFormatter<TWriteBuffer, TReadBuffer, TrimColor> inner;

    public TrimColorNameFormatter(bool ignoreCase)
    {
        inner = new EnumAsStringFormatter<TWriteBuffer, TReadBuffer, TrimColor>(ignoreCase);
    }

    public void Initialize(MessagePackFormatterResolver resolver) => inner.Initialize(resolver);

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TrimColor value) => inner.Serialize(ref buffer, ref state, value);

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TrimColor value) => inner.Deserialize(ref buffer, ref state, ref value);
}

[MessagePackObject]
public class TrimFactoryByAttribute
{
    [Key(0)]
    [MessagePackFormatter(typeof(TrimColorNameFactory), true)]
    public TrimColor Color { get; set; }
}

[MessagePackObject]
public class TrimFactoryByGenericAttribute
{
    [Key(0)]
    [MessagePackFormatter<TrimColorNameFactoryForGenericAttribute>(true)]
    public TrimColor Color { get; set; }
}

[MessagePackObject]
public class TrimOpenFormatterByAttribute
{
    [Key(0)]
    [MessagePackFormatter(typeof(TrimColorNameFormatter<,>), true)]
    public TrimColor Color { get; set; }
}

// A member-level [MessagePackFormatter] is interpreted at run time by the reflection formatters: they read FactoryType
// and Arguments from the attribute and construct the named type through its public constructors. A typeof in an
// attribute keeps the type and not its constructors, so trimmed, all three forms failed with "no accessible
// constructor" until the attribute's Type parameter (and the type parameter of the generic form) carried
// DynamicallyAccessedMembers, which makes every application of the attribute keep them.
public class TrimmedFormatterAttributeTests
{
    static readonly byte[] Green = [0x91, 0xa5, (byte)'G', (byte)'r', (byte)'e', (byte)'e', (byte)'n'];

    // only a formatter built with ignoreCase: true reads this, so the constructor argument reached the named type
    static readonly byte[] LowerCaseGreen = [0x91, 0xa5, (byte)'g', (byte)'r', (byte)'e', (byte)'e', (byte)'n'];

    [Fact]
    public void Factory()
    {
        Assert.Equal(Green, Trimmed.Serialize(new TrimFactoryByAttribute { Color = TrimColor.Green }, Chains.Default));
        Assert.Equal(TrimColor.Green, Trimmed.Deserialize<TrimFactoryByAttribute>(LowerCaseGreen, Chains.Default).Color);
    }

    [Fact]
    public void Factory_GenericAttribute()
    {
        Assert.Equal(Green, Trimmed.Serialize(new TrimFactoryByGenericAttribute { Color = TrimColor.Green }, Chains.Default));
        Assert.Equal(TrimColor.Green, Trimmed.Deserialize<TrimFactoryByGenericAttribute>(LowerCaseGreen, Chains.Default).Color);
    }

    [Fact]
    public void OpenFormatter()
    {
        Assert.Equal(Green, Trimmed.Serialize(new TrimOpenFormatterByAttribute { Color = TrimColor.Green }, Chains.Default));
        Assert.Equal(TrimColor.Green, Trimmed.Deserialize<TrimOpenFormatterByAttribute>(LowerCaseGreen, Chains.Default).Color);
    }
}
