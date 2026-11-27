using BenchmarkDotNet.Attributes;
using MessagePack;
using MessagePack.Formatters;
using SerializerFoundation;

// PrimitiveObjectFormatter.Deserialize: where should nil sit in the dispatch?
//
// Background. An object slot is read by wire type: a ladder of range compares (positive fixint, negative
// fixint, fixmap, fixarray, fixstr) and then a switch over the single-code tokens, nil among them. So a
// nil takes five failed compares and the switch's indirect jump before it does its one byte of work. In
// a typed model an object member is mostly nil: the RE:Dox corpus (RedoxBenchmark) declares 15 object
// members and all 887 of their values in the documents are nil. Nil is also the only token that
// allocates nothing, since every other path boxes, or builds a string, array or dictionary, so it is
// the one path where the dispatch is the whole cost.
//
// Candidates are bench-local copies of the library's Deserialize, claimed for object by a factory placed
// first, so the rows differ in the dispatch order and nothing else:
//   Shipping  the library (ObjectFallbackFormatter -> PrimitiveObjectFormatter): nil in the switch when
//             MEASURED was taken, nil first since ADOPTED
//   Control   the copy of the library as it was, nil in the switch: tied Shipping before the adoption
//   NilFirst  the copy with `if (code == Nil)` ahead of the ladder
// and two rows that only attribute the cost of a nil, not candidates:
//   NilReadFirst  TryReadNil ahead of everything, with no peek before it (one buffer touch for a nil)
//   NilNoStore    the same, and the slot is left alone when it already holds null (no reference store,
//                 so no write barrier; the reused array is all null after the first call)
// Every row reads into the same object?[] through Deserialize(ref), which reuses an array of the right
// length: read by value, each call allocates an 800 KB array and the rows measure that allocation and
// its GCs (455 us for 100,000 nils, the three rows within noise of each other; first attempt, discarded).
// Distributions, an object?[] of 100,000 elements each (the predictor pitfall):
//   Nil       every element nil
//   NilHalf   nil or a positive fixint at random: the nil test itself is unpredictable
//   Fixint    every element a positive fixint (a boxed byte): what the first compare served until now
//   String    every element a 1-8 character string (fixstr)
//   Typed     mostly nil with another token now and then: 15 nils to one empty array
//
// Setup is self-verifying (every candidate reads the same graph as the library, element by element);
// VerifyCandidates (--verify) runs it for every distribution.
//
// MEASURED (i7-13700KF, .NET 11.0.0, ShortRun, four runs for the first three rows and two for the
// attribution rows; ns/element, the range over the runs):
//              Shipping     Control      NilFirst     NilReadFirst  NilNoStore
//   Nil        3.47-3.61    3.44-3.51    3.46-3.55    3.25          3.08-3.35
//   NilHalf    10.6-10.9    10.6-10.8    9.7-10.0     10.2-10.8     10.4-10.7
//   Fixint     9.3-10.3     9.6-10.7     9.2-9.9      9.5-9.8       10.0-10.1
//   String     24.3-25.8    25.3-26.1    25.3-25.9    25.6-26.1     25.5-25.6
//   Typed      3.7-4.2      3.7-4.0      3.6-4.1      3.4-3.7       2.9-3.2
// Control ties Shipping (the extra hop through ObjectFallbackFormatter is not visible). NilFirst:
//   - does nothing for a nil the predictor expects (Nil 0.99-1.03 of Control, Typed 0.99-1.06). The five compares
//     and the indirect jump it removes are all predicted, and the 3.5 ns a nil costs is not in them;
//   - gains 8% (0.91-0.93, all four runs) where nil and non-nil alternate at random (NilHalf): after the
//     mispredict the nil path is shorter;
//   - costs the other tokens nothing measurable (Fixint, String: inside the run-to-run band).
// Where the 3.5 ns is: reading the nil with one buffer touch instead of a peek and a read is 6%
// (NilReadFirst), not storing the null a little more; the rest is around the formatter rather than in
// it (the array loop, the interface call, the state it carries). Not pursued here.
// VERDICT: harmless and small. It pays on mixed object data and not on a typed model's always-nil
// members, so it moves nothing in RedoxBenchmark.
// DECISION (neuecc, 2026-11-26): adopt. PrimitiveObjectFormatter.Deserialize tests nil ahead of the
// ladder and the switch lost its nil case.
// ADOPTED, one ShortRun with the change in the library (ns/element, Shipping | Control | NilFirst):
//   Nil 3.40 | 3.78 | 3.52    NilHalf 9.41 | 9.96 | 9.29    Fixint 9.21 | 9.75 | 9.18
//   String 24.7 | 25.5 | 25.4    Typed 3.57 | 3.66 | 3.94
// Shipping now reads as NilFirst on NilHalf (it read 10.6-10.9 before). The other rows sit within 8%
// of their earlier ranges, in both directions (Control read 3.78 on Nil): the same run-to-run band.
//
// Usage:
//   dotnet run -c Release -- --verify
//   dotnet run -c Release -- --filter *ObjectNilFirst* --no-disasm
public class ObjectNilFirstBenchmark
{
    public const int N = 100_000;

    [Params("Nil", "NilHalf", "Fixint", "String", "Typed")]
    public string Dist = "Nil";

    byte[] payload = default!;
    object?[]? reused;
    MessagePackSerializerOptions control = default!;
    MessagePackSerializerOptions nilFirst = default!;
    MessagePackSerializerOptions nilReadFirst = default!;
    MessagePackSerializerOptions nilNoStore = default!;

    [GlobalSetup]
    public void Setup()
    {
        var rand = new System.Random(42);
        var data = new object?[N];
        for (int i = 0; i < N; i++)
        {
            data[i] = Dist switch
            {
                "Nil" => null,
                "NilHalf" => rand.Next(2) == 0 ? null : (byte)rand.Next(0, 128),
                "Fixint" => (byte)rand.Next(0, 128),
                "String" => new string((char)('a' + rand.Next(26)), rand.Next(1, 9)),
                _ => i % 16 == 15 ? Array.Empty<object?>() : null,
            };
        }

        payload = MessagePackSerializer.Serialize(data);
        control = ObjectNilOrder.Options<NilInSwitch>();
        nilFirst = ObjectNilOrder.Options<NilAhead>();
        nilReadFirst = ObjectNilOrder.Options<NilReadAhead>();
        nilNoStore = ObjectNilOrder.Options<NilReadAheadNoStore>();

        reused = new object?[N];
        var expected = MessagePackSerializer.Deserialize<object?[]>(payload)!;
        foreach (var (name, options) in new[] { ("Control", control), ("NilFirst", nilFirst), ("NilReadFirst", nilReadFirst), ("NilNoStore", nilNoStore) })
        {
            var actual = MessagePackSerializer.Deserialize<object?[]>(payload, options)!;
            if (actual.Length != expected.Length) throw new InvalidOperationException($"verify failed ({Dist}): {name} length");
            for (int i = 0; i < expected.Length; i++)
            {
                bool same = expected[i] is object?[] e ? actual[i] is object?[] a && a.Length == e.Length : Equals(expected[i], actual[i]) && expected[i]?.GetType() == actual[i]?.GetType();
                if (!same) throw new InvalidOperationException($"verify failed ({Dist}): {name} element {i}");
            }
        }
    }

    [Benchmark(Baseline = true)]
    public object?[] Shipping()
    {
        MessagePackSerializer.Deserialize(payload, ref reused);
        return reused!;
    }

    [Benchmark]
    public object?[] Control()
    {
        MessagePackSerializer.Deserialize(payload, ref reused, control);
        return reused!;
    }

    [Benchmark]
    public object?[] NilFirst()
    {
        MessagePackSerializer.Deserialize(payload, ref reused, nilFirst);
        return reused!;
    }

    [Benchmark]
    public object?[] NilReadFirst()
    {
        MessagePackSerializer.Deserialize(payload, ref reused, nilReadFirst);
        return reused!;
    }

    [Benchmark]
    public object?[] NilNoStore()
    {
        MessagePackSerializer.Deserialize(payload, ref reused, nilNoStore);
        return reused!;
    }

    /// <summary>--verify: every distribution's Setup gate.</summary>
    public static void VerifyCandidates()
    {
        foreach (var dist in new[] { "Nil", "NilHalf", "Fixint", "String", "Typed" })
        {
            var bench = new ObjectNilFirstBenchmark { Dist = dist };
            bench.Setup();

            // the rows read into a reused array: each must hand back that array, filled like a fresh read
            var expected = MessagePackSerializer.Deserialize<object?[]>(bench.payload)!;
            var target = bench.reused;
            foreach (var (name, row) in new (string, Func<object?[]>)[] { ("Shipping", bench.Shipping), ("Control", bench.Control), ("NilFirst", bench.NilFirst), ("NilReadFirst", bench.NilReadFirst), ("NilNoStore", bench.NilNoStore) })
            {
                Array.Fill(target!, "stale");
                var actual = row();
                if (!ReferenceEquals(actual, target)) throw new InvalidOperationException($"{name} ({dist}): the array was not reused");
                for (int i = 0; i < expected.Length; i++)
                {
                    bool same = expected[i] is object[] ? actual[i] is object[] : Equals(expected[i], actual[i]);
                    if (!same) throw new InvalidOperationException($"{name} ({dist}): element {i} after a reused read");
                }
            }
        }
    }
}

internal static class ObjectNilOrder
{
    /// <summary>The default factory chain with object claimed first by <see cref="ObjectNilOrderFormatter{TWriteBuffer, TReadBuffer, TOrder}"/>.</summary>
    public static MessagePackSerializerOptions Options<TOrder>()
        where TOrder : struct, INilOrder
    {
        return new MessagePackSerializerOptions(new MessagePackFormatterResolver([new ObjectNilOrderFactory<TOrder>(), MessagePackFormatterFactory.Default]));
    }
}

internal sealed partial class ObjectNilOrderFactory<TOrder> : MessagePackFormatterFactory
    where TOrder : struct, INilOrder
{
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
    {
        return type == typeof(object) ? new ObjectNilOrderFormatter<TWriteBuffer, TReadBuffer, TOrder>() : null;
    }
}

internal interface INilOrder
{
    /// <summary>0 = as shipped, 1 = compare the peeked code with nil first, 2 = TryReadNil first, 3 = 2 and no store over a null slot.</summary>
    static abstract int Mode { get; }
}

internal readonly struct NilInSwitch : INilOrder
{
    public static int Mode => 0;
}

internal readonly struct NilAhead : INilOrder
{
    public static int Mode => 1;
}

internal readonly struct NilReadAhead : INilOrder
{
    public static int Mode => 2;
}

internal readonly struct NilReadAheadNoStore : INilOrder
{
    public static int Mode => 3;
}

// MsgPack104 / MsgPack113 / MsgPack115: a copy of the library's self-contained object protocol
#pragma warning disable MsgPack104

/// <summary>PrimitiveObjectFormatter.Deserialize, copied; <typeparamref name="TOrder"/> moves the nil test ahead of the ladder.</summary>
internal sealed class ObjectNilOrderFormatter<TWriteBuffer, TReadBuffer, TOrder> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, object?>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
    where TOrder : struct, INilOrder
{
    readonly PrimitiveObjectFormatter<TWriteBuffer, TReadBuffer> shipping = new();
    IMessagePackFormatter<TWriteBuffer, TReadBuffer, object?> element = null!;

    public void Initialize(MessagePackFormatterResolver resolver)
    {
        shipping.Initialize(resolver);
        element = resolver.GetFormatter<TWriteBuffer, TReadBuffer, object?>();
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, object? value) => shipping.Serialize(ref buffer, ref state, value);

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref object? value)
    {
        if (TOrder.Mode >= 2 && buffer.TryReadNil())
        {
            if (TOrder.Mode == 2 || value is not null)
            {
                value = null;
            }
            return;
        }

        if (!buffer.TryPeek(out var code))
        {
            throw new MessagePackSerializationException("Truncated MessagePack data reading object.");
        }

        if (TOrder.Mode == 1 && code == MessagePackCode.Nil)
        {
            buffer.TryReadNil();
            value = null;
            return;
        }

        if (code <= MessagePackCode.MaxFixInt)
        {
            value = buffer.ReadByte();
            return;
        }
        if (code >= MessagePackCode.MinNegativeFixInt)
        {
            value = buffer.ReadSByte();
            return;
        }
        if (code < MessagePackCode.MinFixArray)
        {
            value = DeserializeMap(ref buffer, ref state);
            return;
        }
        if (code < MessagePackCode.MinFixStr)
        {
            value = DeserializeArray(ref buffer, ref state);
            return;
        }
        if (code < MessagePackCode.Nil)
        {
            value = buffer.ReadString();
            return;
        }

        switch (code)
        {
            case MessagePackCode.Nil:
                buffer.TryReadNil();
                value = null;
                return;
            case MessagePackCode.False:
            case MessagePackCode.True:
                value = buffer.ReadBoolean();
                return;
            case MessagePackCode.Int8: value = buffer.ReadSByte(); return;
            case MessagePackCode.Int16: value = buffer.ReadInt16(); return;
            case MessagePackCode.Int32: value = buffer.ReadInt32(); return;
            case MessagePackCode.Int64: value = buffer.ReadInt64(); return;
            case MessagePackCode.UInt8: value = buffer.ReadByte(); return;
            case MessagePackCode.UInt16: value = buffer.ReadUInt16(); return;
            case MessagePackCode.UInt32: value = buffer.ReadUInt32(); return;
            case MessagePackCode.UInt64: value = buffer.ReadUInt64(); return;
            case MessagePackCode.Float32: value = buffer.ReadSingle(); return;
            case MessagePackCode.Float64: value = buffer.ReadDouble(); return;
            case MessagePackCode.Str8:
            case MessagePackCode.Str16:
            case MessagePackCode.Str32:
                value = buffer.ReadString();
                return;
            case MessagePackCode.Bin8:
            case MessagePackCode.Bin16:
            case MessagePackCode.Bin32:
                value = buffer.ReadBinary();
                return;
            case MessagePackCode.FixExt1:
            case MessagePackCode.FixExt2:
            case MessagePackCode.FixExt4:
            case MessagePackCode.FixExt8:
            case MessagePackCode.FixExt16:
            case MessagePackCode.Ext8:
            case MessagePackCode.Ext16:
            case MessagePackCode.Ext32:
                value = buffer.ReadTimestamp();
                return;
            case MessagePackCode.Array16:
            case MessagePackCode.Array32:
                value = DeserializeArray(ref buffer, ref state);
                return;
            case MessagePackCode.Map16:
            case MessagePackCode.Map32:
                value = DeserializeMap(ref buffer, ref state);
                return;
            default:
                throw new MessagePackSerializationException($"Unrecognized MessagePack code 0x{code:x2} reading object.");
        }
    }

    object?[] DeserializeArray(ref TReadBuffer buffer, ref DeserializeState state)
    {
        var length = buffer.ReadArrayHeader(ref state);
        if (length == 0)
        {
            return Array.Empty<object?>();
        }
        state.Enter();

        var array = new object?[length];
        var f = element;
        for (int i = 0; i < array.Length; i++)
        {
            f.Deserialize(ref buffer, ref state, ref array[i]);
        }
        state.Exit();
        return array;
    }

    Dictionary<object, object?> DeserializeMap(ref TReadBuffer buffer, ref DeserializeState state)
    {
        var length = buffer.ReadMapHeader(ref state);
        state.Enter();

        var dictionary = new Dictionary<object, object?>(Math.Min(length, 1024));
        for (int i = 0; i < length; i++)
        {
            object? key = null;
            object? val = null;
            element.Deserialize(ref buffer, ref state, ref key);
            element.Deserialize(ref buffer, ref state, ref val);
            dictionary.Add(key!, val);
        }
        state.Exit();
        return dictionary;
    }
}
