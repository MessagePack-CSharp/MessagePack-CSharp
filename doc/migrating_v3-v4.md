# Migrating from MessagePack v3 to v4

Before you migrate, note that as of December 2026 there are three options:

* Stay on v3: no new features, but the maintainers (@AArnott / @neuecc) keep providing security updates
* Move to [Nerdbank.MessagePack](https://github.com/AArnott/Nerdbank.MessagePack/): a new MessagePack serializer designed by maintainer @AArnott
* Move to MessagePack for C# v4: feature-compatible and wire-compatible with v3, redesigned by maintainer @neuecc

This document explains how to migrate from v3 to v4.

The wire format is unchanged: v3 and v4 read each other's data, including `[MessagePackObject]` arrays and maps, `[Union]`, Typeless and the LZ4 envelopes. The API has source-breaking changes, and a few defaults are stricter.

Work through the sections in order. Most of the steps are compile errors that name their fix; [section 7](#7-behaviour-differences) lists the changes the compiler does not report.

1. [Packages](#1-packages)
2. [Attributes](#2-attributes)
3. [Options and resolvers](#3-options-and-resolvers)
4. [MessagePackSerializer](#4-messagepackserializer)
5. [Custom formatters](#5-custom-formatters)
6. [MessagePackWriter / MessagePackReader](#6-messagepackwriter--messagepackreader)
7. [Behaviour differences](#7-behaviour-differences)

Target frameworks: `netstandard2.0`, `netstandard2.1`, `net9.0`, `net10.0`, `net11.0`. A project that declares `[MessagePackObject]` types needs C# 9 or later (`<LangVersion>9.0</LangVersion>` on `net48` / `netstandard2.0`).

## 1. Packages

| v3 | v4 |
|---|---|
| `MessagePack` | `MessagePack` (includes the attributes, the source generator and the analyzers) |
| `MessagePack.Annotations` | Type-forwarding shim. Keep an explicit 4.x reference while any dependency built against v3 references it (otherwise CS0433); remove it afterwards. |
| `MessagePackAnalyzer` | Remove. |
| LZ4 (built in) | Add `MessagePack.LZ4`. |
| `MessagePack.AspNetCoreMvcFormatter` | Same name (`net10.0`). |
| `Microsoft.AspNetCore.SignalR.Protocols.MessagePack` | `MessagePack.SignalR` (`net10.0`). |
| `MessagePack.UnityShims` | Same name. |
| `MessagePack.ReactiveProperty`, `MessagePack.Experimental` | No v4 version. |
| Unity: the v3 UPM package | `MessagePack` from NuGet (NuGetForUnity), plus the UPM package at its new path for the UnityEngine types: `https://github.com/MessagePack-CSharp/MessagePack-CSharp.git?path=src/MessagePack.Unity#v4.0.0`. Unity 2022.3.12f1 or later. |

New in v4: `MessagePack.Zstandard`.

`MessagePack.LZ4` uses native libraries (x64 / arm64; no x86). A .NET Framework exe must set `<PlatformTarget>x64</PlatformTarget>` or a `RuntimeIdentifier`.

## 2. Attributes

Unchanged: `[MessagePackObject]`, `[Key]`, `[IgnoreMember]`, `[SerializationConstructor]`, `IMessagePackSerializationCallbackReceiver`, `[DataContract]` / `[DataMember]`.

| v3 | v4 |
|---|---|
| `[Union(0, typeof(Dog))]` | `[UnionTag(typeof(Dog), 0)]` or `[UnionTag<Dog>(0)]`. The root type also needs `[MessagePackObject]`. |
| `[Union(0, "Assembly.Qualified.Name")]` | Removed. Use `typeof`. |
| `[MessagePackFormatter(typeof(MyFormatter))]` | Names a factory or an open generic formatter: `typeof(MyFormatterFactory)` / `typeof(MyFormatter<,>)`. The property is `FactoryType`. |
| `[MessagePackAssumedFormattable(typeof(T))]` | `[assembly: MessagePackKnownType(typeof(T))]` |
| `[MessagePackKnownFormatter]`, `[ExcludeFormatterFromSourceGeneratedResolver]`, `[GeneratedMessagePackResolver]`, `[CompositeResolver]` | Remove. Generated formatters register themselves. |
| An attribute derived from `MessagePackObjectAttribute` | `MessagePackObjectAttribute` is sealed. Apply `[MessagePackObject]` directly. |

The generic forms (`[UnionTag<T>]`, `[MessagePackSerializable<T>]`, `[MessagePackFormatter<T>]`) exist on `net9.0` and later only. `netstandard` projects and Unity use the `typeof` forms.

## 3. Options and resolvers

Resolvers became factories. A chain of factories goes into one resolver, and the resolver into the options:

```csharp
var factory = MessagePackFormatterFactory.Combine(new MyFormatterFactory(), MessagePackFormatterFactory.Default);
var options = new MessagePackSerializerOptions(new MessagePackFormatterResolver(factory));
```

Create the resolver once and keep the options in a static field: the resolver holds the formatter cache.

| v3 | v4 |
|---|---|
| `MessagePackSerializerOptions.Standard` | `MessagePackSerializerOptions.Default` |
| `MessagePackSerializer.DefaultOptions = ...` | Removed. Pass the options to each call. |
| `options.WithResolver(resolver)` | `options with { Resolver = resolver }` |
| `IFormatterResolver` | `MessagePackFormatterResolver` |
| `StandardResolver.Instance` | `MessagePackFormatterFactory.Default` |
| `StandardResolverAllowPrivate` | `[MessagePackObject(AllowPrivate = true)]` on each type (declared `partial`) |
| `ContractlessStandardResolver` | `MessagePackFormatterFactory.Default.WithContractless()` |
| `ContractlessStandardResolverAllowPrivate` | `MessagePackFormatterFactory.Default.WithContractless(allowPrivate: true)` |
| `CompositeResolver.Create(a, b)`, `StaticCompositeResolver` | `MessagePackFormatterFactory.Combine(a, b)` |
| `TypelessContractlessStandardResolver`, `TypelessObjectResolver`, `MessagePackSerializer.Typeless` | `MessagePackFormatterFactory.Default.WithTypeless(TypelessTypeLoader.LoadAnyType())`. `LoadAnyType` is `[Obsolete]` (a warning: trusted data only); for anything else use `TypelessTypeLoader.AllowedTypes(...)`. |
| `options.WithOmitAssemblyVersion(true)` | `WithTypeless(loader, omitAssemblyVersion: true)` |
| `options.WithAllowAssemblyVersionMismatch(true)` | `TypelessTypeLoader.LoadAnyType(allowAssemblyVersionMismatch: true)` |
| `DynamicEnumAsStringResolver` | `Combine(new GenericEnumAsStringFormatterFactory(), Default)`, or `EnumAsString = true` on the `[MessagePackObject]` |
| `DynamicEnumAsStringIgnoreCaseResolver` | `new GenericEnumAsStringFormatterFactory(ignoreCase: true)` |
| `NativeDateTimeResolver` | `Combine(NativeDateTimeFormatterFactory.Instance, Default)` |
| `NativeGuidResolver`, `NativeDecimalResolver` | `MessagePackFormatterFactory.DotNetOptimized`. It changes `Guid`, `decimal`, `DateTime`, `DateTimeOffset` and `BitArray` together; for one member use `[MessagePackFormatter(typeof(DotNetOptimizedFormatterFactory))]`. |
| `ImmutableCollectionResolver`, `BuiltinResolver`, `DynamicGenericResolver`, `DynamicObjectResolver`, `DynamicUnionResolver`, `AttributeFormatterResolver`, `SourceGeneratedFormatterResolver` | Part of `Default`. Remove. |
| `ExpandoObjectResolver` | `Combine(new ExpandoObjectFormatterFactory(), Default)` (`[Obsolete]`: trusted data only) |
| `UnityResolver` | `MessagePackFormatterFactory.Default.WithUnity()` (`DefaultAot.WithUnity()` for IL2CPP) |
| `UnityBlitResolver`, `UnityBlitWithPrimitiveArrayResolver` | Removed. |
| `options.WithCompression(MessagePackCompression.Lz4Block)` | `options.WithLz4Block()` |
| `options.WithCompression(MessagePackCompression.Lz4BlockArray)` | `options.WithLz4BlockArray()` |
| `options.WithSecurity(MessagePackSecurity.UntrustedData)` | On by default. Remove. |
| `MessagePackSecurity.MaximumObjectGraphDepth` | `options with { MaxDepth = ... }` (default 500) |
| `options.WithOldSpec()`, `WithPool`, `WithSuggestedContiguousMemorySize`, `WithCompressionMinLength` | Removed. |

Native AOT and IL2CPP use `MessagePackSerializerOptions.DefaultAot` / `MessagePackFormatterFactory.DefaultAot`. Declare root types the generator cannot see with `[MessagePackSerializable(typeof(Person[]))]` on a partial class.

A generic `[MessagePackObject]` type from another assembly is prepared only by that assembly's generator. v3's generator created the formatter for `Envelope<OrderLine>` in the project that used it; under `DefaultAot`, v4 serves the instantiations the declaring assembly mentions (a member, or `[MessagePackSerializable(typeof(Envelope<int>))]` there). For a type argument that assembly cannot name, derive a `[MessagePackObject]` class from `Envelope<OrderLine>` in the using project. The default chain (JIT) is not affected.

## 4. MessagePackSerializer

| v3 | v4 |
|---|---|
| `Deserialize<T>(ReadOnlyMemory<byte>)` | `Deserialize<T>(memory.Span)` |
| `Deserialize<T>(bytes, out int bytesRead)` | Removed. For several messages on one stream use `DeserializeMessagesAsync`. |
| `MessagePackStreamReader` | `DeserializeMessagesAsync` / `DeserializeElementsAsync` |
| `Serialize(ref writer, value, options)` | `writer.Serialize(value, options)` |
| `Deserialize<T>(ref reader, options)` | `reader.Deserialize<T>(options)` |
| `SerializeToJson(value, options)` | `ConvertToJson(Serialize(value, options))`, with options that do not compress |
| `options: null` | Throws `ArgumentNullException`. Pass options, or use the overload without them. |

## 5. Custom formatters

A formatter is generic over the buffers and no longer takes the options. Declare it `partial` and leave the buffer constraints out; the generator adds them.

```csharp
// v3
public class PointFormatter : IMessagePackFormatter<Point>
{
    public void Serialize(ref MessagePackWriter writer, Point value, MessagePackSerializerOptions options) { ... }
    public Point Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options) { ... }
}

// v4
public sealed partial class PointFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Point>
{
    public void Initialize(MessagePackFormatterResolver resolver) { }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Point value)
    {
        buffer.WriteArrayHeader(2);
        buffer.WriteInt32(value.X);
        buffer.WriteInt32(value.Y);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Point value)
    {
        var count = buffer.ReadArrayHeader(ref state);
        if (count != 2) throw new MessagePackSerializationException("Invalid Point.");
        value = new Point(buffer.ReadInt32(), buffer.ReadInt32());
    }
}
```

| v3 | v4 |
|---|---|
| `writer.Write(...)` / `reader.ReadXxx()` | `buffer.WriteXxx(...)` / `buffer.ReadXxx()` (names in [section 6](#6-messagepackwriter--messagepackreader)) |
| `return value;` in `Deserialize` | Assign the `ref value` parameter. |
| `options.Resolver.GetFormatterWithVerify<T>()` | In `Initialize`: `resolver.GetFormatter<TWriteBuffer, TReadBuffer, T>()`, kept in a field |
| `options.Security.DepthStep(ref reader)` ... `reader.Depth--` | `state.Enter()` ... `state.Exit()` around each call into another formatter |
| `reader.ReadArrayHeader()` / `ReadMapHeader()` | `buffer.ReadArrayHeader(ref state)` / `buffer.ReadMapHeader(ref state)` |
| Register with `CompositeResolver.Create(formatters, resolvers)` | Write a `MessagePackFormatterFactory` and put it first in `Combine(...)`, or name the formatter with `[MessagePackFormatter(typeof(PointFormatter<,>))]` on the type. |

```csharp
public sealed partial class PointFormatterFactory : MessagePackFormatterFactory
{
#if NET9_0_OR_GREATER
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
#else
    public object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        where TWriteBuffer : struct, IWriteBuffer
        where TReadBuffer : struct, IReadBuffer
#endif
        => type == typeof(Point) ? new PointFormatter<TWriteBuffer, TReadBuffer>() : null;
}
```

- Use the buffer only through its `ref` parameter. Never copy it into a local, a field or a closure (analyzer SF002).
- Formatter code compiled against v3 does not run on v4. Rebuild every library that ships formatters.
- Details and a longer example: [README, Low-Level API](../README.md#low-level-api-imessagepackformatter).

## 6. MessagePackWriter / MessagePackReader

Both types remain for building or reading a message by hand, with new construction and method names. The same method names apply to the buffers inside a formatter.

```csharp
using var writer = new MessagePackWriter();
writer.WriteArrayHeader(2);
writer.WriteInt32(id);
writer.WriteString(name);
byte[] bytes = writer.ToArray(); // or writer.WriteTo(bufferWriter) / WriteTo(stream)

using var reader = new MessagePackReader(bytes);
```

| v3 writer | v4 |
|---|---|
| `new MessagePackWriter(bufferWriter)` ... `Flush()` | `new MessagePackWriter()` ... `ToArray()` / `WriteTo(...)`. No `Flush`. |
| `Write(int)`, `Write(string)`, `Write(bool)`, ... | `WriteInt32`, `WriteString`, `WriteBoolean`, ... (one name per type) |
| `Write(byte[])` | `WriteBinary` |
| `Write(DateTime)` | `WriteTimestamp` |
| `WriteInt32(v)` and the other fixed-width `WriteInt16/64`, `WriteUInt16/32/64` | `WriteForcedInt32(v)` etc. **The v3 names now write the smallest form.** |
| `WriteInt8`, `WriteUInt8` | `WriteForcedInt8`, `WriteForcedUInt8` |
| `WriteExtensionFormatHeader(header)` | `WriteExtHeader(typeCode, length)` |
| `WriteExtensionFormat(result)` | `WriteExtHeader(typeCode, length)` then `WriteRaw(data)` |
| `GetSpan` / `Advance`, `Clone`, `CancellationToken`, `OldSpec` | Removed. |

| v3 reader | v4 |
|---|---|
| `Consumed` | `BytesConsumed` |
| `NextCode` | `TryPeek(out byte code)` |
| `IsNil`, `ReadNil()` | `TryReadNil()` |
| `ReadBytes()` | `ReadBinary()` (a new array), or `ReadBinHeader()` + `ReadRaw(length)` |
| `ReadDateTime()` | `ReadTimestamp()` |
| `ReadExtensionFormatHeader()` | `ReadExtHeader()`, which returns `(TypeCode, DataLength)` |
| `ReadExtensionFormat()` | `ReadExtHeader()` then `ReadRaw(length)` |
| `ReadStringSequence()`, `TryReadStringSpan(...)` | `ReadStringHeader()` then `ReadRaw(length)` |
| `Clone`, `CreatePeekReader`, `Position`, `Sequence`, `Depth`, `CancellationToken` | Removed. |

`MessagePackPrimitives` follows the same renames: `TryWriteInt16/32/64` and `TryWriteUInt16/32/64` now write the smallest form, and the fixed-width forms are `TryWriteForcedXxx`.

## 7. Behaviour differences

Nothing here is a compile error. Check each item against your types and your stored data.

### Reading existing data

| Change | What to do |
|---|---|
| Nullable annotations are enforced: nil for a non-nullable member (`string Name`) throws on read, and null in it throws on write. | Declare the member `string?`, or turn the check off: `new MessagePackFormatterResolver(factory) { ValidateNullableAnnotations = false }`. |
| A `required` member, or a constructor parameter without a default, that the payload omits throws. | Give the parameter a default or drop `required`, or set `ValidateRequiredMembers = false` on the resolver. |
| Decompressed size is capped at 64 MB per message. | `options.WithLz4Block(maxDecompressedSize)` and the matching overloads. |
| `MaxDepth` is 500. | `options with { MaxDepth = ... }` |
| `System.Type` and `ExpandoObject` are no longer on the default chain. | Compose `TypeFormatterFactory` / `ExpandoObjectFormatterFactory` before `Default`. Both are `[Obsolete]`: trusted data only. |
| A non-generic class derived from `List<T>`, `Collection<T>`, `Dictionary<K, V>` etc. is written through its generic interface (elements by their declared type). v3 wrote each element as `object`. | Usually nothing. To keep v3's form, put `[MessagePackFormatter(typeof(NonGenericListFormatterFactory<MyList>))]` on the class. |
| Strings in `object` slots do not go through a custom `string` formatter or string interning. | None. |

### Object construction

| Change | What to do |
|---|---|
| Constructor parameters bind to members by name, never by position (MsgPack004 / MsgPack009). | Rename the parameters to match the members. |
| `[Key]` above 65,535 is an error (MsgPack008). | Renumber. |
| A collection or nested object created by a member initializer is filled in place, not replaced. | Do not initialize a member with a shared mutable instance; use `new()`. |
| An `init` member the payload omits reads as `default`, not as its initializer. | Use `set` where the initializer must survive. |
| A `required` member that the constructor also takes is assigned again after the constructor (MsgPack032). | Mark the constructor `[SetsRequiredMembers]`. |
| Members of ref struct, pointer or by-ref type are skipped (MsgPack005). | Remove the `[Key]`. |

### Other

| Change | What to do |
|---|---|
| Dictionaries and sets are created with a hash-flooding-resistant comparer and keep it after deserialization. | For trusted data: `new MessagePackFormatterResolver(factory) { HashFloodingResistant = false }`. |
| A key type the library cannot hash itself (a tuple, `KeyValuePair`, a type of your own) is accepted and hashes with its own `GetHashCode`. v3's `UntrustedData` refused such a key with `TypeAccessException`. | Give the collection a comparer of your own, or do not key untrusted data by such a type. |
| `StringInterningFormatter` is replaced by `StringInterningFormatterFactory`. The pool belongs to the factory instance and holds strong references. | Compose it before `Default`, share the factory instance to share the pool, and call `Clear()` to empty it. |
| `ConvertToJson` output differs for ext values and `DateTime`. | Do not parse it; it is a diagnostic view. |
| Diagnostic IDs `MsgPack001`-`MsgPack018` have new meanings. | Review `NoWarn` and `.editorconfig` entries for those IDs. |
