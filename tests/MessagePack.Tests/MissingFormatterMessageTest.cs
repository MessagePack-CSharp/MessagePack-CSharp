using SerializerFoundation;

namespace MessagePack.Tests;

public struct MissingProbeValue
{
}

// a plain [MessagePackObject] type the generator never registers: what a chain without the reflection tier
// (DefaultAot) sees when the generator skipped a type or did not run
[MessagePackObject(SuppressSourceGeneration = true)]
public class UngeneratedProbeObject
{
    [Key(0)]
    public int Value { get; set; }
}

// a generic [MessagePackObject] type: its closed forms are prepared by the generator of the assembly that declares
// it and by no other, which the missing-formatter advice has to say
[MessagePackObject]
public class GenericProbeObject<T>
{
    [Key(0)]
    public T? Value { get; set; }
}

// probe target: only ever constructed and discarded by the resolver's fallback-pair probe
// (never serializes anything, so its empty bodies are exempt from the untouched-buffer rule)
#pragma warning disable MsgPack114
public sealed partial class MissingProbeValueFormatter<TWriteBuffer, TReadBuffer>
    : IMessagePackFormatter<TWriteBuffer, TReadBuffer, MissingProbeValue>
{
    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, MissingProbeValue value)
    {
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref MissingProbeValue value)
    {
    }
}
#pragma warning restore MsgPack114

#pragma warning disable MsgPack102
// a factory that serves nothing: every resolution lands on MissingMessagePackFormatter
sealed class NullFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType) => null;
}

// SIMULATION of a downlevel-compiled generated factory: serves the type, but only for
// the fallback pairs its generated Type-based dispatch knows; unknown pairs return null
sealed class FallbackOnlyFactory : MessagePackFormatterFactory
{
    public override object? CreateFormatter(Type writeBufferType, Type readBufferType, Type valueType)
    {
        if (valueType == typeof(MissingProbeValue) &&
            writeBufferType == typeof(CompatibleArrayPoolListWriteBuffer) &&
            readBufferType == typeof(CompatibleReadOnlySpanReadBuffer))
        {
            return new MissingProbeValueFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer>();
        }
        return null;
    }
}
#pragma warning restore MsgPack102

// The missing-formatter exception must identify the buffer pair, and must distinguish
// "type not registered" from "type registered, but the requesting ref struct pair is
// unservable" (= a downlevel-compiled library) — the resolver probes a fallback pair
// when a ref struct pair resolution comes back null, and only a positive probe adds
// the downlevel hint.
public class MissingFormatterMessageTest
{
    [Fact]
    public void ServableDownlevelGetsPairAndHint()
    {
        var resolver = new MessagePackFormatterResolver(new FallbackOnlyFactory());
        var formatter = resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, MissingProbeValue>();

        var message = CaptureSerializeMessage(formatter);
        Assert.Contains(nameof(MissingProbeValue), message);
        Assert.Contains(nameof(FallbackOnlyFactory), message);
        Assert.Contains(nameof(ArrayPoolListWriteBuffer), message);
        Assert.Contains(nameof(ReadOnlySpanReadBuffer), message);
        Assert.Contains("net9.0", message);
    }

    [Fact]
    public void NotRegisteredGetsPairWithoutHint()
    {
        var resolver = new MessagePackFormatterResolver(new NullFactory());
        var formatter = resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, MissingProbeValue>();

        var message = CaptureSerializeMessage(formatter);
        Assert.Contains(nameof(ArrayPoolListWriteBuffer), message);
        Assert.Contains(nameof(ReadOnlySpanReadBuffer), message);
        Assert.DoesNotContain("net9.0", message);
        Assert.DoesNotContain("[MessagePackObject]", message);
    }

    [Fact]
    public void UngeneratedObjectPointsAtTheBuild()
    {
        // the Type-first advice ([MessagePackSerializable]) is a dead end for a plain annotated type (MsgPack022)
        var resolver = new MessagePackFormatterResolver(new NullFactory());
        var formatter = resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, UngeneratedProbeObject>();

        InvalidOperationException? caught = null;
        var buffer = default(ArrayPoolListWriteBuffer);
        var state = new SerializeState();
        try
        {
            formatter.Serialize(ref buffer, ref state, new UngeneratedProbeObject());
        }
        catch (InvalidOperationException e)
        {
            caught = e;
        }

        Assert.NotNull(caught);
        Assert.Contains(nameof(UngeneratedProbeObject), caught.Message);
        Assert.Contains("SuppressSourceGeneration", caught.Message);
        Assert.Contains("does not register it", caught.Message);
        Assert.DoesNotContain("declare it on a partial factory", caught.Message);
    }

    [Fact]
    public void GenericObjectSaysWhichAssemblyHasToDeclareIt()
    {
        // the root declaration is the right advice in the assembly that declares the generic type and a dead end in
        // every other one (MsgPack022): Envelope<OrderLine> with the envelope in a library was sent round in a circle
        var resolver = new MessagePackFormatterResolver(new NullFactory());
        var message = CaptureMessage(resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, GenericProbeObject<Guid>>(), new GenericProbeObject<Guid>());
        Assert.Contains("[MessagePackSerializable(typeof(GenericProbeObject<Guid>))]", message);
        Assert.Contains("the assembly that declares it", message);
        Assert.Contains("MsgPack022", message);

        // a built-in generic over the same type keeps the plain advice: that declaration works anywhere
        var list = CaptureMessage(resolver.GetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, List<GenericProbeObject<Guid>>>(), []);
        Assert.Contains("declare it on a partial factory", list);
        Assert.DoesNotContain("MsgPack022", list);
    }

    static string CaptureMessage<T>(IMessagePackFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T> formatter, T value)
    {
        var buffer = default(ArrayPoolListWriteBuffer);
        var state = new SerializeState();
        try
        {
            formatter.Serialize(ref buffer, ref state, value);
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
        Assert.Fail("the formatter was expected to be missing");
        return "";
    }

    [Fact]
    public void FallbackPairMissingGetsPairWithoutHint()
    {
        // non-ref-struct pair: nothing to probe (the request itself was a fallback pair)
        var resolver = new MessagePackFormatterResolver(new NullFactory());
        var formatter = resolver.GetFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer, MissingProbeValue>();

        InvalidOperationException? caught = null;
        var buffer = new CompatibleArrayPoolListWriteBuffer();
        try
        {
            var state = new SerializeState();
            formatter.Serialize(ref buffer, ref state, default);
        }
        catch (InvalidOperationException e)
        {
            caught = e;
        }
        finally
        {
            buffer.Dispose();
        }

        Assert.NotNull(caught);
        Assert.Contains(nameof(CompatibleArrayPoolListWriteBuffer), caught.Message);
        Assert.Contains(nameof(CompatibleReadOnlySpanReadBuffer), caught.Message);
        Assert.DoesNotContain("net9.0", caught.Message);
    }

    static string CaptureSerializeMessage(IMessagePackFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, MissingProbeValue> formatter)
    {
        InvalidOperationException? caught = null;
        var buffer = default(ArrayPoolListWriteBuffer);
        var state = new SerializeState();
        try
        {
            formatter.Serialize(ref buffer, ref state, default);
        }
        catch (InvalidOperationException e)
        {
            caught = e;
        }
        Assert.NotNull(caught);
        return caught.Message;
    }
}
