using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MessagePack.SourceGenerator;

/// <summary>
/// Emits one formatter class per [MessagePackObject] type. Output shape follows the
/// measured house style:
///   Serialize   - direct-writable members (and headers/keys) are batched into shared
///                 reservations: one GetReference over the summed worst-case sizes, a
///                 register-resident offset, one Advance per run (PocoPerValueVsBatchBenchmark: -11..16%
///                 vs per-value calls). A member without a direct writer flushes the run
///                 and dispatches through its formatter field, which is where String and
///                 DateTime now live (see DirectKind: their wire form is chain-configurable).
///                 The formatter call reads value.X exactly once, as its argument, so a
///                 property returning a different string per call can no longer diverge the
///                 reservation from the write. String keys stay fused as pre-encoded
///                 header+utf8 blobs via UnsafeWriteRaw (compile-time constants; measured
///                 no defusion penalty on BenchPerson).
///   Deserialize - per-value loop+switch (int keys) or utf8 in-place key match (string
///                 keys); unknown keys/extra array slots are skipped for version
///                 tolerance. Measured equal to straight-line reads (the decode chain
///                 dominates), and it handles count mismatches naturally.
///                 Types with a matched constructor or init-only members read into locals
///                 and construct at the end (`new T(args) { inits }`), whatever the caller
///                 supplied; the parameterless-settable shape refills the instance it gets or
///                 constructs, member by member (ReflectionObjectFormatter's mode split).
///   Nested      - formatters resolved once in Initialize into interface fields
///                 (NestedFormatterDispatchBenchmark: per-call resolution is strictly worse).
///   AllowPrivate- the formatter is emitted as a nested class inside the (partial) target
///                 type, which is what grants private-member access without reflection.
/// </summary>
static class ObjectEmitter
{
    public static string HintName(ObjectModel model) => model.EmitNested
        ? ObjectParser.Sanitize(model.FullTypeName) + "Formatter"
        : model.FormatterName;

    // wide seenMembers tier: stackalloc up to this many members, heap array beyond
    const int StackallocSeenMembersLimit = 256;

    /// <summary>
    /// How the emitted code spells the library and BCL names it uses. A formatter in MessagePack.Generated uses the
    /// simple names under using directives placed INSIDE the namespace block: C# consults those before the global
    /// namespace, so a consumer type named Unsafe, IWriteBuffer, BinaryPrimitives or MaxInt32Length cannot hide them
    /// (the MessagePack namespace itself is reached as the parent namespace, before the global one, for the same
    /// reason). A formatter nested in the consumer's own type (AllowPrivate) sits in their namespace, where a type of
    /// theirs wins over any using directive, so it names every type in full; its only directives are the ones the
    /// buffer extension methods (buffer.WriteNil(), buffer.Skip(), ...) need to be found, and extension lookup is not
    /// hidden by a type of the same name.
    /// </summary>
    internal sealed class Names
    {
        public static readonly Names Simple = new(
            formatter: "IMessagePackFormatter",
            resolver: "MessagePackFormatterResolver",
            serializeState: "SerializeState",
            deserializeState: "DeserializeState",
            exception: "MessagePackSerializationException",
            helper: "SourceGeneratorHelper",
            primitives: "",
            unsafeType: "Unsafe",
            binaryPrimitives: "BinaryPrimitives",
            noInlining: "[MethodImpl(MethodImplOptions.NoInlining)]",
            writeBuffer: "IWriteBuffer",
            readBuffer: "IReadBuffer",
            stringFormatter: "Formatters.StringFormatter",
            messagePack: "",
            serializerFoundation: "");

        public static readonly Names Qualified = new(
            formatter: "global::MessagePack.IMessagePackFormatter",
            resolver: "global::MessagePack.MessagePackFormatterResolver",
            serializeState: "global::MessagePack.SerializeState",
            deserializeState: "global::MessagePack.DeserializeState",
            exception: "global::MessagePack.MessagePackSerializationException",
            helper: "global::MessagePack.SourceGeneratorHelper",
            primitives: "global::MessagePack.MessagePackPrimitives.",
            unsafeType: "global::System.Runtime.CompilerServices.Unsafe",
            binaryPrimitives: "global::System.Buffers.Binary.BinaryPrimitives",
            noInlining: "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]",
            writeBuffer: "global::SerializerFoundation.IWriteBuffer",
            readBuffer: "global::SerializerFoundation.IReadBuffer",
            stringFormatter: "global::MessagePack.Formatters.StringFormatter",
            messagePack: "global::MessagePack.",
            serializerFoundation: "global::SerializerFoundation.");

        Names(string formatter, string resolver, string serializeState, string deserializeState, string exception, string helper, string primitives, string unsafeType, string binaryPrimitives, string noInlining, string writeBuffer, string readBuffer, string stringFormatter, string messagePack, string serializerFoundation)
        {
            Formatter = formatter;
            Resolver = resolver;
            SerializeState = serializeState;
            DeserializeState = deserializeState;
            Exception = exception;
            Helper = helper;
            Primitives = primitives;
            Unsafe = unsafeType;
            BinaryPrimitives = binaryPrimitives;
            NoInlining = noInlining;
            IWriteBuffer = writeBuffer;
            IReadBuffer = readBuffer;
            StringFormatter = stringFormatter;
            MessagePack = messagePack;
            SerializerFoundation = serializerFoundation;
        }

        public string Formatter { get; }
        public string Resolver { get; }
        public string SerializeState { get; }
        public string DeserializeState { get; }
        public string Exception { get; }
        public string Helper { get; }
        /// <summary>Prefix of the MessagePackPrimitives statics (the UnsafeWrite* calls and Max*Length constants): empty under the using static.</summary>
        public string Primitives { get; }
        public string Unsafe { get; }
        public string BinaryPrimitives { get; }
        public string NoInlining { get; }
        public string IWriteBuffer { get; }
        public string IReadBuffer { get; }
        /// <summary>The stock string formatter a string member's field is tested against (reached through the parent MessagePack namespace in simple form).</summary>
        public string StringFormatter { get; }
        /// <summary>Prefix of the other MessagePack types (the EnumAsString trees): empty under the using, and the
        /// parent namespace reaches Formatters.</summary>
        public string MessagePack { get; }
        /// <summary>Prefix of the SerializerFoundation types: empty under the using.</summary>
        public string SerializerFoundation { get; }

        /// <summary>The directives the simple names rely on; written inside the MessagePack.Generated block.</summary>
        public static void EmitUsings(CodeWriter writer, bool primitives)
        {
            writer.Line("using SerializerFoundation;");
            if (primitives)
            {
                writer.Line("using System.Buffers.Binary;");
                writer.Line("using System.Runtime.CompilerServices;");
            }
            writer.Line("using MessagePack;");
            if (primitives)
            {
                writer.Line("using static MessagePack.MessagePackPrimitives;");
            }
            writer.Line();
        }
    }

    // the spelling for the formatter being emitted (one EmitFormatter per thread at a time)
    [ThreadStatic]
    static Names? current;

    static Names N => current ?? Names.Simple;

    static string ValueType(ObjectModel model) => model.IsValueType ? model.FullTypeName : model.FullTypeName + "?";

    static string FormatterTypeParameters(ObjectModel model) => model.TypeParameterList.Length == 0
        ? "TWriteBuffer, TReadBuffer"
        : "TWriteBuffer, TReadBuffer, " + model.TypeParameterList;

    public static string EmitFormatter(ObjectModel model)
    {
        var writer = CodeWriter.Rent();
        var valueType = ValueType(model);

        writer.FileHeader();
        writer.Line();

        current = model.EmitNested ? Names.Qualified : Names.Simple;
        var containers = new List<CodeWriter.BlockScope>();
        if (model.EmitNested)
        {
            // extension methods only (every type name below is fully qualified), see Names
            writer.Line("using SerializerFoundation;");
            writer.Line("using MessagePack;");
            writer.Line();
            foreach (var declaration in model.NestedDeclarations)
            {
                containers.Add(writer.Block(declaration));
            }
            // EnumAsString name formatters of the private enums only this type can name (the others are shared, in
            // MessagePack.Generated)
            foreach (var enumNames in model.EnumNames)
            {
                if (enumNames.Nested)
                {
                    EmitEnumNamesClass(writer, enumNames);
                    writer.Line();
                }
            }
            if (model.PrivateHarvestedBuiltIns.Length > 0)
            {
                // the innermost declaration is the (non-generic) partial type itself: the one scope that can name its
                // private nested types, so it carries the factory that constructs their formatters and the module
                // initializer that registers them (the generated factory in MessagePack.Generated cannot)
                writer.Line("sealed class MessagePackPrivateTypesFactory : global::MessagePack.MessagePackFormatterFactory");
                using (writer.OpenScope())
                {
                    writer.Line("internal static readonly MessagePackPrivateTypesFactory Instance = new MessagePackPrivateTypesFactory();");
                    writer.Line();
                    writer.Line("#if NET9_0_OR_GREATER");
                    writer.Line("public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(global::System.Type type)");
                    writer.Line("#else");
                    writer.Line("public object? CreateFormatter<TWriteBuffer, TReadBuffer>(global::System.Type type)");
                    writer.Line("    where TWriteBuffer : struct, global::SerializerFoundation.IWriteBuffer");
                    writer.Line("    where TReadBuffer : struct, global::SerializerFoundation.IReadBuffer");
                    writer.Line("#endif");
                    using (writer.OpenScope())
                    {
                        foreach (var harvested in model.PrivateHarvestedBuiltIns)
                        {
                            writer.Line($"if (type == typeof({harvested.ClosedTypeName})) return {harvested.FormatterConstruction};");
                        }
                        writer.Line("return null;");
                    }
                    writer.Line();
                    BufferPairs.AppendCreateFormatterDispatch(writer);
                }
                writer.Line();
                writer.Line("[global::System.Runtime.CompilerServices.ModuleInitializer]");
                writer.Line("internal static void MessagePackRegisterPrivateTypes()");
                using (writer.OpenScope())
                {
                    foreach (var harvested in model.PrivateHarvestedBuiltIns)
                    {
                        writer.Line($"global::MessagePack.SourceGeneratedFormatterFactory.Instance.RegisterHarvested<{harvested.ClosedTypeName}>(MessagePackPrivateTypesFactory.Instance);");
                    }
                }
                writer.Line();
            }
        }
        else
        {
            containers.Add(writer.Block("namespace MessagePack.Generated"));
            Names.EmitUsings(writer, primitives: true);
        }

        writer.Line($"internal sealed class {model.FormatterName}<{FormatterTypeParameters(model)}> : {N.Formatter}<TWriteBuffer, TReadBuffer, {valueType}>");
        writer.Indent();
        EmitBufferConstraints(writer, N);
        foreach (var clause in model.WhereClauses)
        {
            writer.Line(clause);
        }
        writer.Unindent();
        using (writer.OpenScope())
        {
            foreach (var member in model.Members)
            {
                if (member.Direct == DirectKind.None)
                {
                    writer.Line($"{N.Formatter}<TWriteBuffer, TReadBuffer, {member.TypeName}> f_{member.Id} = null!;");
                }
            }
            // validation flags snapshot the resolver's configuration: the flags are part of the formatter graph's
            // identity, so strict and lenient resolvers coexist
            if (AnyRequired(model))
            {
                writer.Line("bool validateRequired;");
            }
            if (AnyNullCheck(model))
            {
                writer.Line("bool validateNull;");
            }

            if (model.IsStringKey && model.UnknownMembersName is not null)
            {
                // the packet replay refuses a transplanted entry whose key this type declares (see WriteUnknownStringKeyed)
                var keys = model.Members.AsArray().Select(static m => "new byte[] { " + string.Join(", ", Encoding.UTF8.GetBytes(m.StringKey).Select(static b => $"0x{b:x2}")) + " }");
                writer.Line($"static readonly byte[][] declaredKeysUtf8 = new byte[][] {{ {string.Join(", ", keys)} }};");
            }

            writer.Line();
            writer.Line($"public void Initialize({N.Resolver} resolver)");
            using (writer.OpenScope())
            {
                // EnumAsString leaves, one EnumAsStringFormatter per enum and buffer pair across the members
                var enumLeaves = new Dictionary<string, string>(StringComparer.Ordinal);
                var enumLocals = 0;
                foreach (var member in model.Members)
                {
                    if (member.EnumNames is { } enumNames)
                    {
                        var built = EmitEnumNameNode(writer, enumNames, "TWriteBuffer", "TReadBuffer", enumLeaves, ref enumLocals);
                        // the cast erases nullability-annotation differences between the tree's types and the member's
                        writer.Line($"f_{member.Id} = ({N.Formatter}<TWriteBuffer, TReadBuffer, {member.TypeName}>){built};");
                    }
                    else if (member.CustomFormatter is { FactoryNew: { } factoryNew })
                    {
                        // through the resolver: the factory is treated like one of the chain, so a factory serving the
                        // member only over the Compatible buffers (a netstandard-built library) reroutes the whole graph
                        // there instead of failing here (MessagePackFormatterResolver.CreateFormatterWith)
                        writer.Line($"f_{member.Id} = resolver.CreateFormatterWith<TWriteBuffer, TReadBuffer, {member.TypeName}>({factoryNew});");
                    }
                    else if (member.CustomFormatter is { FormatterNew: { } formatterNew })
                    {
                        // the cast erases nullability-annotation differences between the formatter's T and the member's
                        // declared type
                        writer.Line($"f_{member.Id} = ({N.Formatter}<TWriteBuffer, TReadBuffer, {member.TypeName}>){formatterNew};");
                        writer.Line($"f_{member.Id}.Initialize(resolver);");
                    }
                    else if (member.Direct == DirectKind.None)
                    {
                        writer.Line($"f_{member.Id} = resolver.GetFormatter<TWriteBuffer, TReadBuffer, {member.TypeName}>();");
                    }
                }
                if (AnyRequired(model))
                {
                    writer.Line("validateRequired = resolver.ValidateRequiredMembers;");
                }
                if (AnyNullCheck(model))
                {
                    writer.Line("validateNull = resolver.ValidateNullableAnnotations;");
                }
            }

            writer.Line();
            EmitSerialize(writer, model, valueType);
            writer.Line();
            EmitDeserialize(writer, model, valueType);
            if (AnyRequired(model))
            {
                writer.Line();
                EmitRequiredThrowHelper(writer, model);
            }
            if (AnyDeserializeNullCheck(model))
            {
                writer.Line();
                EmitNullThrowHelper(writer, model);
            }
            if (AnySerializeNullCheck(model))
            {
                writer.Line();
                EmitSerializeNullThrowHelper(writer, model);
            }
        }

        for (int i = containers.Count - 1; i >= 0; i--)
        {
            containers[i].Dispose();
        }
        current = null;
        return writer.ToStringAndReturn();
    }

    internal static void EmitBufferConstraints(CodeWriter writer, Names names)
    {
        writer.Line($"where TWriteBuffer : struct, {names.IWriteBuffer}");
        writer.Line("#if NET9_0_OR_GREATER");
        writer.Line(", allows ref struct");
        writer.Line("#endif");
        writer.Line($"where TReadBuffer : struct, {names.IReadBuffer}");
        writer.Line("#if NET9_0_OR_GREATER");
        writer.Line(", allows ref struct");
        writer.Line("#endif");
    }

    // EnumAsString: builds a member's formatter tree bottom-up and returns the local holding its root. A container is
    // created here (never the resolver's shared instance), takes its enum-bearing slots through the initializer
    // interface, then Initialize resolves the slots left null. Leaves are shared per enum and buffer pair.
    static string EmitEnumNameNode(CodeWriter writer, EnumNameNode node, string writeBuffer, string readBuffer, Dictionary<string, string> leaves, ref int locals)
    {
        if (node.FormatterName is null)
        {
            var key = writeBuffer + "|" + node.TypeName;
            if (!leaves.TryGetValue(key, out var leaf))
            {
                leaf = "enumNames" + locals++;
                writer.Line(node.NameFormatter is { } generated
                    ? $"var {leaf} = new {generated}<{writeBuffer}, {readBuffer}>();"
                    : $"var {leaf} = new {N.MessagePack}Formatters.EnumAsStringFormatter<{writeBuffer}, {readBuffer}, {node.TypeName}>();");
                writer.Line($"{leaf}.Initialize(resolver);");
                leaves.Add(key, leaf);
            }
            return leaf;
        }

        var first = node.First is { } firstNode ? EmitEnumNameNode(writer, firstNode, writeBuffer, readBuffer, leaves, ref locals) : null;
        var second = node.Second is { } secondNode ? EmitEnumNameNode(writer, secondNode, writeBuffer, readBuffer, leaves, ref locals) : null;
        // a staged IEnumerable<T> source writes its elements over the Compatible pair, through the same tree over those buffers
        var staged = node.Staged && node.First is { } stagedNode
            ? EmitEnumNameNode(writer, stagedNode, N.SerializerFoundation + "CompatibleArrayPoolListWriteBuffer", N.SerializerFoundation + "CompatibleReadOnlySpanReadBuffer", leaves, ref locals)
            : null;

        var local = "enumNames" + locals++;
        var typeArguments = string.Join(", ", node.TypeArguments.AsArray());
        writer.Line($"var {local} = new {N.MessagePack}Formatters.{node.FormatterName}<{writeBuffer}, {readBuffer}, {typeArguments}>({node.ConstructorArguments});");
        if (node.KeyValue)
        {
            writer.Line($"(({N.MessagePack}IKeyValueFormatterInitializer<{writeBuffer}, {readBuffer}, {typeArguments}>){local}).Initialize({first ?? "null"}, {second ?? "null"});");
        }
        else
        {
            writer.Line($"(({N.MessagePack}ICollectionFormatterInitializer<{writeBuffer}, {readBuffer}, {typeArguments}>){local}).Initialize({first});");
            if (staged is not null)
            {
                writer.Line($"(({N.MessagePack}IStagedCollectionFormatterInitializer<{typeArguments}>){local}).InitializeStaged({staged});");
            }
        }
        writer.Line($"{local}.Initialize(resolver);");
        return local;
    }

    /// <summary>The shared file of one enum's EnumAsString name formatter, in MessagePack.Generated.</summary>
    public static string EmitEnumNames(EnumNamesModel model)
    {
        var writer = CodeWriter.Rent();
        writer.FileHeader();
        writer.Line();
        current = Names.Simple;
        using (writer.Block("namespace MessagePack.Generated"))
        {
            Names.EmitUsings(writer, primitives: true);
            EmitEnumNamesClass(writer, model);
        }
        current = null;
        return writer.ToStringAndReturn();
    }

    // EnumAsStringFormatter's wire with the names compiled in. A declared value writes its pre-encoded str, and a str that
    // lies whole in the current window is compared as UTF-8 in place. Everything else (an undeclared value, a [Flags]
    // combination, a str across the window's end, nil, any other name) takes EnumAsStringFormatter's own path through
    // Enum.ToString / Enum.TryParse, with the [EnumMember] renames translated inside a [Flags] combination.
    static void EmitEnumNamesClass(CodeWriter writer, EnumNamesModel model)
    {
        var enumType = model.EnumTypeName;
        var writes = model.Writes.AsArray();
        var reads = model.Reads.AsArray();
        var translates = model.Renames.Length > 0;

        // a nested one serves a private enum (CS0051 above private) and only its containing type's formatter uses it
        writer.Line($"{(model.Nested ? "private" : "internal")} sealed class {model.FormatterName}<TWriteBuffer, TReadBuffer> : {N.Formatter}<TWriteBuffer, TReadBuffer, {enumType}>");
        writer.Indent();
        EmitBufferConstraints(writer, N);
        writer.Unindent();
        using (writer.OpenScope())
        {
            // one str token (header + UTF-8) per name, shared by the write switch and the read compare
            var tokens = new Dictionary<string, (string Field, int HeaderLength, int Utf8Length)>(StringComparer.Ordinal);
            foreach (var name in writes.Select(static w => w.Name).Concat(reads.Select(static r => r.Name)))
            {
                if (tokens.ContainsKey(name))
                {
                    continue;
                }
                var blob = EncodeStringKeyBlob(name);
                var utf8Length = Encoding.UTF8.GetByteCount(name);
                var field = "Name" + tokens.Count;
                tokens.Add(name, (field, blob.Length - utf8Length, utf8Length));
                writer.Line($"static global::System.ReadOnlySpan<byte> {field} => new byte[] {{ {string.Join(", ", blob.Select(static b => $"0x{b:x2}"))} }}; // \"{Escape(name)}\"");
            }
            writer.Line();

            writer.Line($"public void Initialize({N.Resolver} resolver)");
            using (writer.OpenScope())
            {
            }
            writer.Line();

            writer.Line($"public void Serialize(ref TWriteBuffer buffer, ref {N.SerializeState} state, {enumType} value)");
            using (writer.OpenScope())
            {
                using (writer.Block("switch (value)"))
                {
                    foreach (var write in writes)
                    {
                        writer.Line($"case {write.Member}:");
                        writer.Indent();
                        writer.Line($"buffer.WriteRaw({tokens[write.Name].Field});");
                        writer.Line("return;");
                        writer.Unindent();
                    }
                }
                writer.Line("// an undeclared value, or a [Flags] combination");
                writer.Line("buffer.WriteString(UndeclaredName(value));");
            }
            writer.Line();

            writer.Line($"public void Deserialize(ref TReadBuffer buffer, ref {N.DeserializeState} state, ref {enumType} value)");
            using (writer.OpenScope())
            {
                writer.Line("// a str that lies whole in the current window: the declared names compare in place, with no string");
                using (writer.Block($"if ({N.Primitives}TryReadStringSpan(buffer.GetUnreadSpan(), out var utf8, out var tokenSize) == {N.MessagePack}DecodeResult.Success)"))
                {
                    using (writer.Block("switch (utf8.Length)"))
                    {
                        foreach (var group in reads.GroupBy(r => tokens[r.Name].Utf8Length).OrderBy(static g => g.Key))
                        {
                            writer.Line($"case {group.Key}:");
                            writer.Indent();
                            foreach (var read in group)
                            {
                                var token = tokens[read.Name];
                                using (writer.Block($"if (global::System.MemoryExtensions.SequenceEqual(utf8, {token.Field}.Slice({token.HeaderLength})))"))
                                {
                                    writer.Line($"value = {read.Member};");
                                    writer.Line("buffer.Advance(tokenSize);");
                                    writer.Line("return;");
                                }
                            }
                            writer.Line("break;");
                            writer.Unindent();
                        }
                    }
                }
                writer.Line("// nil, a str across the window's end, or another name");
                writer.Line("value = Parse(buffer.ReadString());");
            }
            writer.Line();

            writer.Line($"static {enumType} Parse(string? name)");
            using (writer.OpenScope())
            {
                using (writer.Block("if (name is null)"))
                {
                    writer.Line($"{N.Helper}.ThrowUnexpectedNilWhileDeserializing<{enumType}>();");
                }
                using (writer.Block("switch (name)"))
                {
                    foreach (var read in reads)
                    {
                        writer.Line($"case \"{Escape(read.Name)}\":");
                        writer.Indent();
                        writer.Line($"return {read.Member};");
                        writer.Unindent();
                    }
                }
                writer.Line("// numeric text or a combination of names");
                writer.Line(translates
                    ? "var clrNames = name.IndexOf(\", \", global::System.StringComparison.Ordinal) >= 0 ? TranslateNames(name, toClr: true) : name;"
                    : "var clrNames = name;");
                using (writer.Block($"if (!global::System.Enum.TryParse<{enumType}>(clrNames, false, out var parsed))"))
                {
                    writer.Line($"{N.Helper}.ThrowInvalidEnumName<{enumType}>(name);");
                }
                writer.Line("return parsed;");
            }
            writer.Line();

            writer.Line($"static string UndeclaredName({enumType} value)");
            using (writer.OpenScope())
            {
                writer.Line("var names = value.ToString();");
                writer.Line(translates
                    ? "return names.IndexOf(\", \", global::System.StringComparison.Ordinal) >= 0 ? TranslateNames(names, toClr: false) : names;"
                    : "return names;");
            }

            if (translates)
            {
                // a [Flags] combination: Enum spells it in CLR names, the wire in the renamed ones
                writer.Line();
                writer.Line("static string TranslateNames(string items, bool toClr)");
                using (writer.OpenScope())
                {
                    writer.Line("var elements = items.Split(',');");
                    using (writer.Block("for (int i = 0; i < elements.Length; i++)"))
                    {
                        writer.Line("var element = elements[i];");
                        using (writer.Block("if (i > 0 && element.Length > 0 && element[0] == ' ')"))
                        {
                            writer.Line("element = element.Substring(1);");
                        }
                        writer.Line("elements[i] = toClr ? ToClrName(element) : ToSerializedName(element);");
                    }
                    writer.Line("return string.Join(\", \", elements);");
                }
                EmitNameSwitch(writer, "ToClrName", model.Renames.AsArray().GroupBy(static r => r.Name, StringComparer.Ordinal).Select(static g => (From: g.Key, To: g.Last().Member)));
                EmitNameSwitch(writer, "ToSerializedName", model.Renames.AsArray().Select(static r => (From: r.Member, To: r.Name)));
            }
        }

        static void EmitNameSwitch(CodeWriter writer, string method, IEnumerable<(string From, string To)> pairs)
        {
            writer.Line();
            writer.Line($"static string {method}(string name)");
            using (writer.OpenScope())
            {
                using (writer.Block("switch (name)"))
                {
                    foreach (var (from, to) in pairs)
                    {
                        writer.Line($"case \"{Escape(from)}\":");
                        writer.Indent();
                        writer.Line($"return \"{Escape(to)}\";");
                        writer.Unindent();
                    }
                }
                writer.Line("return name;");
            }
        }
    }

    static void EmitSerialize(CodeWriter writer, ObjectModel model, string valueType)
    {
        var p = N.Primitives;
        // NoInlining, for the reason EmitDeserialize gives. Measured on the write side (SimdjsonTwitterBenchmark):
        // inlined into a caller chain whose budget is spent, a nested object's Serialize keeps GetReference, Advance,
        // UnsafeWriteRaw, UnsafeWriteUInt64 and its members' formatters as real calls (a quarter of the CPU samples);
        // pinned as a call, the same map formatter went from 5.05 us to 3.72 us.
        writer.Line(N.NoInlining);
        writer.Line($"public void Serialize(ref TWriteBuffer buffer, ref {N.SerializeState} state, {valueType} value)");
        using var body = writer.OpenScope();
        if (!model.IsValueType)
        {
            using (writer.Block("if (value is null)")) // `is null`: a user-defined == (TextValue, string) would make `== null` ambiguous (CS0034)
            {
                writer.Line("buffer.WriteNil();");
                writer.Line("return;");
            }
            writer.Line();
        }
        if (model.AllowCircularReferences)
        {
            // register-before-write: a cycle back into an in-progress ancestor takes the back-reference branch
            // naturally
            using (writer.Block("if (state.TrackCircularReference(value, out var circularReferenceId))"))
            {
                writer.Line("buffer.WriteCircularReferenceBackReference(circularReferenceId);");
                writer.Line("return;");
            }
            writer.Line();
        }
        EmitCallback(writer, model.OnBeforeSerialize, model, "value", "OnBeforeSerialize");
        writer.Line("state.Enter();");
        EmitWideFrameProbe(writer, model);
        writer.Line();
        if (model.UnknownMembersName is { } unknownName)
        {
            // read once: the header count and the replay below must see the same packet
            writer.Line($"var unknownMembers = value.{Identifier(unknownName)};");
        }

        // batched write runs: consecutive direct-writable items share one reservation
        var sizes = new List<string>();
        var writes = new List<string>();
        var comments = new List<string?>();

        void Direct(string sizeExpression, string writeCall, string? comment = null)
        {
            sizes.Add(sizeExpression);
            writes.Add(writeCall);
            comments.Add(comment);
        }

        static string Trailing(string? comment) => comment is null ? "" : $" // {comment}";

        void Flush()
        {
            if (writes.Count == 0)
            {
                return;
            }
            if (writes.Count == 1)
            {
                // a lone item needs no offset chain
                writer.Line($"buffer.Advance({writes[0].Replace("{DEST}", $"ref buffer.GetReference({sizes[0]})")});{Trailing(comments[0])}");
            }
            else
            {
                using (writer.OpenScope())
                {
                    writer.Line($"ref var d = ref buffer.GetReference({string.Join(" + ", sizes)});");
                    writer.Line("var w = 0;");
                    for (int i = 0; i < writes.Count; i++)
                    {
                        writer.Line($"w += {writes[i].Replace("{DEST}", $"ref {N.Unsafe}.Add(ref d, w)")};{Trailing(comments[i])}");
                    }
                    writer.Line("buffer.Advance(w);");
                }
            }
            sizes.Clear();
            writes.Clear();
            comments.Clear();
        }

        if (model.AllowCircularReferences)
        {
            // the envelope joins the same reservation run as the member header that follows
            Direct("1", $"{p}UnsafeWriteFixArrayHeader({{DEST}}, 2)", "circular-reference envelope [id, body]");
            Direct($"{p}MaxUInt32Length", $"{p}UnsafeWriteUInt32({{DEST}}, circularReferenceId)");
        }

        if (!model.IsStringKey)
        {
            var count = model.MaxIntKey + 1;
            var hasKeyHoles = model.Members.Length < count;
            if (model.UnknownMembersName is null)
            {
                Direct(
                    count <= 15 ? "1" : $"{p}MaxArrayHeaderLength",
                    count <= 15 ? $"{p}UnsafeWriteFixArrayHeader({{DEST}}, {count})" : $"{p}UnsafeWriteArrayHeader({{DEST}}, {count})");
            }
            else
            {
                // captured trailing elements extend the array: the count is dynamic,
                // but the reservation stays a constant worst case and the header simply joins the same fused run with a
                // runtime count
                writer.Line($"var arrayCount = {N.Helper}.GetUnknownArrayCount(unknownMembers, {count});");
                if (hasKeyHoles)
                {
                    // captured entries ascend by index, so one cursor serves every hole and hands the trailing replay
                    // its remaining entries
                    writer.Line("var unknownReplayedCount = 0;");
                }
                Direct($"{p}MaxArrayHeaderLength", $"{p}UnsafeWriteArrayHeader({{DEST}}, arrayCount)");
            }

            var byKey = model.Members.AsArray().ToDictionary(static m => m.IntKey);
            for (int key = 0; key <= model.MaxIntKey; key++)
            {
                if (byKey.TryGetValue(key, out var member))
                {
                    EmitValueWrite(writer, member, (size, call) => Direct(size, call), Flush);
                }
                else if (model.UnknownMembersName is null)
                {
                    Direct("1", $"{p}UnsafeWriteNil({{DEST}})", $"key {key}: no member"); // key hole
                }
                else
                {
                    // a hole may replay a captured entry of unbounded size (a wider writer's value at this retired
                    // key), so it leaves the fused constant run and goes through the cursor: entry or nil padding
                    Flush();
                    writer.Line($"buffer.WriteUnknownIntKeyedHole(unknownMembers, ref unknownReplayedCount, {key});");
                }
            }
        }
        else
        {
            var count = model.Members.Length;
            if (model.UnknownMembersName is null)
            {
                Direct(
                    count <= 15 ? "1" : $"{p}MaxMapHeaderLength",
                    count <= 15 ? $"{p}UnsafeWriteFixMapHeader({{DEST}}, {count})" : $"{p}UnsafeWriteMapHeader({{DEST}}, {count})");
            }
            else
            {
                writer.Line($"var mapCount = unknownMembers is null ? {count} : {count} + unknownMembers.Count;");
                Direct($"{p}MaxMapHeaderLength", $"{p}UnsafeWriteMapHeader({{DEST}}, mapCount)");
            }

            foreach (var member in model.Members)
            {
                // key = compile-time constant: header + utf8 pre-encoded into one blob,
                // written as a raw copy (the byte[]-to-ReadOnlySpan argument conversion compiles to RVA static data,
                // no allocation). Both the blob and its size are constants,
                // so the reservation can never diverge from the write.
                var keyBlob = EncodeStringKeyBlob(member.StringKey);
                Direct(
                    keyBlob.Length.ToString(),
                    $"{p}UnsafeWriteRaw({{DEST}}, new byte[] {{ {string.Join(", ", keyBlob.Select(static b => $"0x{b:x2}"))} }})",
                    $"\"{Escape(member.StringKey)}\"");
                EmitValueWrite(writer, member, (size, call) => Direct(size, call), Flush);
            }
        }

        Flush();
        if (model.UnknownMembersName is not null)
        {
            using (writer.Block("if (unknownMembers is not null)"))
            {
                writer.Line(model.IsStringKey
                    ? "buffer.WriteUnknownStringKeyed(unknownMembers, declaredKeysUtf8);"
                    : model.Members.Length < model.MaxIntKey + 1
                        ? $"buffer.WriteUnknownIntKeyed(unknownMembers, {model.MaxIntKey + 1}, unknownReplayedCount);"
                        : $"buffer.WriteUnknownIntKeyed(unknownMembers, {model.MaxIntKey + 1});");
            }
        }
        writer.Line("state.Exit();");
    }

    // a shadowed base declaration is unreachable through `value.Name` (that binds to the derived member);
    // the cast through its declaring type reaches the hidden storage
    static string MemberAccess(MemberModel member, string target) =>
        member.BaseCastType is null ? $"{target}.{Identifier(member.Name)}" : $"(({member.BaseCastType}){target}).{Identifier(member.Name)}";

    static string Identifier(string name) => ObjectParser.Identifier(name);

    static void EmitValueWrite(CodeWriter writer, MemberModel member, Action<string, string> direct, Action flush)
    {
        if (member.Direct == DirectKind.None)
        {
            flush();
            var valueAccess = member.IsDynamic ? $"(object?){MemberAccess(member, "value")}" : MemberAccess(member, "value");
            if (NeedsNullCheckOnSerialize(member))
            {
                // the getter is read once into a local the check and the write share
                using (writer.OpenScope())
                {
                    writer.Line($"var nn_{member.Id} = {valueAccess};");
                    writer.Line($"if (nn_{member.Id} is null && validateNull) {{ ThrowNullValueForNonNullableMemberOnSerialize(\"{member.Name}\"); }}");
                    EmitMemberWrite(writer, member, $"nn_{member.Id}");
                }
                return;
            }
            EmitMemberWrite(writer, member, valueAccess);
            return;
        }

        EmitDirectWrite(member, direct);
    }

    // a member that goes through its formatter field (or, for string, the stock formatter's inlined write)
    static void EmitMemberWrite(CodeWriter writer, MemberModel member, string valueAccess)
    {
        if (member.IsString)
        {
            using (writer.Block($"if ({IsStockString(member)})"))
            {
                writer.Line($"buffer.WriteString({valueAccess});");
            }
            using (writer.Block("else"))
            {
                writer.Line($"f_{member.Id}.Serialize(ref buffer, ref state, {valueAccess});");
            }
            return;
        }
        writer.Line($"f_{member.Id}.Serialize(ref buffer, ref state, {valueAccess});");
    }

    // a direct-writable primitive joins the fused reservation run
    static void EmitDirectWrite(MemberModel member, Action<string, string> direct)
    {
        var access = MemberAccess(member, "value");
        var p = N.Primitives;
        var (writeCall, size) = member.Direct switch
        {
            DirectKind.Int32 => ("UnsafeWriteInt32", "MaxInt32Length"),
            DirectKind.UInt32 => ("UnsafeWriteUInt32", "MaxUInt32Length"),
            DirectKind.Int64 => ("UnsafeWriteInt64", "MaxInt64Length"),
            DirectKind.UInt64 => ("UnsafeWriteUInt64", "MaxUInt64Length"),
            DirectKind.Int16 => ("UnsafeWriteInt16", "MaxInt16Length"),
            DirectKind.UInt16 => ("UnsafeWriteUInt16", "MaxUInt16Length"),
            DirectKind.Byte => ("UnsafeWriteByte", "MaxUInt8Length"),
            DirectKind.SByte => ("UnsafeWriteSByte", "MaxInt8Length"),
            DirectKind.Boolean => ("UnsafeWriteBoolean", "1"),
            DirectKind.Char => ("UnsafeWriteChar", "MaxUInt16Length"),
            DirectKind.Single => ("UnsafeWriteSingle", "MaxFloat32Length"),
            DirectKind.Double => ("UnsafeWriteDouble", "MaxFloat64Length"),
            _ => throw new InvalidOperationException(),
        };
        if (size != "1")
        {
            size = p + size; // a Max*Length constant, not the literal byte count
        }
        if (member.DirectNullable)
        {
            // nil (1 byte) stays under the primitive's max, so the reservation is the same and the nil-or-value choice
            // is one expression inside the fused run
            direct(size, $"{access} is {{ }} nv_{member.Id} ? {p}{writeCall}({{DEST}}, nv_{member.Id}) : {p}UnsafeWriteNil({{DEST}})");
            return;
        }
        direct(size, $"{p}{writeCall}({{DEST}}, {access})");
    }

    static void EmitDeserialize(CodeWriter writer, ObjectModel model, string valueType)
    {
        // NoInlining keeps the formatter a standalone compilation unit.
        // Measured (MapKeyEmitShapeBenchmark): when PGO devirtualizes the entry's formatter call and inlines this body
        // into the caller, the inline budget starves the body's own callees (BinaryPrimitives reads,
        // Advance, ReadString all stay real calls), costing 1.9x on map deserialize; pinned as a direct call,
        // the body compiles clean and ties the best shape.
        writer.Line(N.NoInlining);
        writer.Line($"public void Deserialize(ref TReadBuffer buffer, ref {N.DeserializeState} state, ref {valueType} value)");
        using (writer.OpenScope())
        {
            using (writer.Block("if (buffer.TryReadNil())"))
            {
                if (model.IsValueType)
                {
                    writer.Line($"throw new {N.Exception}(\"code Nil cannot deserialize into the non-nullable struct '{model.FullTypeName}'.\");");
                }
                else
                {
                    writer.Line("value = null;");
                    writer.Line("return;");
                }
            }
            writer.Line();

            if (!model.UseConstruction)
            {
                if (model.AllowCircularReferences)
                {
                    using (writer.Block("if (buffer.TryReadCircularReferenceBackReference(out var circularReferenceId))"))
                    {
                        writer.Line($"value = state.ResolveCircularReference<{model.FullTypeName}>(circularReferenceId);");
                        writer.Line("return;");
                    }
                    writer.Line();
                    writer.Line("var envelopeCount = buffer.ReadArrayHeader(ref state);");
                    using (writer.Block("if (envelopeCount != 2)"))
                    {
                        writer.Line($"throw new {N.Exception}(\"Deserializing '{model.FullTypeName}' expected the circular-reference envelope [id, body] (a 2-element array) but the array header claims \" + envelopeCount + \" elements\");");
                    }
                    writer.Line("var circularReferenceDefinitionId = buffer.ReadUInt32();");
                }
                writer.Line(model.IsValueType
                    ? "var result = value;"
                    : $"var result = value ?? new {model.FullTypeName}(){RequiredDefaultsInitializer(model)};");
                if (model.AllowCircularReferences)
                {
                    // register-before-populate: back-references inside the members below (a cycle)
                    // resolve to this in-progress instance
                    writer.Line("state.RegisterCircularReference(circularReferenceDefinitionId, result);");
                }
                writer.Line("state.Enter();");
                EmitWideFrameProbe(writer, model);
                writer.Line();
                EmitReadLoop(writer, model, EmitPopulateRead);
                EmitUnknownMembersAssign(writer, model);
                writer.Line("state.Exit();");
                EmitCallback(writer, model.OnAfterDeserialize, model, "result", "OnAfterDeserialize");
                writer.Line("value = result;");
            }
            else
            {
                // construction shape (a constructor-bound, init-only or required member), and structs: always a fresh
                // instance, whatever the caller or the owning member holds. An existing instance cannot take a
                // constructor-bound or init-only member, so "populating" it would silently keep that member's old
                // value (a parent's `Child = new Child(0)` initializer surviving a read of Child(42)); the rule is a
                // collection's: refill in place what can be refilled, construct anew what cannot
                // (ReflectionObjectFormatter's Arguments-mode rule is the same).
                EmitConstructCore(writer, model);
                writer.Line("value = constructed;");
            }
        }
    }

    // The stack half of the depth guard for a type with many or large members. Enter asks the runtime for stack every
    // 16th level, which leaves room for 16 levels of about 5 KB (the runtime guarantees 128 KB past a probe, and the
    // throw itself takes 40 to 48 KB of that). A generated method holds a value of every member in its frame, more in
    // unoptimized code than in optimized: a self-referencing class of 200 `decimal?` members took 13 KB a level, and
    // 24 KB of payload, 120 levels deep and well inside MaxDepth, ended the process on a 1 MB thread. Such a type asks
    // on every level, right after Enter, which covers the next level's frame; for any other type nothing is emitted.
    // The measure is the members' sizes added up (a reference or anything smaller counts 8): the frames that broke
    // the 16-level margin began at about 1,200 (150 strings, 104 decimals, 77 `decimal?`, 34 structs of 64 bytes,
    // 8 structs of 512), and the probe starts at 512. A size the declaration does not tell (a struct, a tuple, a type
    // parameter) is asked of the runtime, where Unsafe.SizeOf is a constant and the test folds away.
    const int WideFrameBytes = 512;

    static void EmitWideFrameProbe(CodeWriter writer, ObjectModel model)
    {
        var known = 0;
        var unknown = new List<(string TypeName, int Count)>();
        foreach (var member in model.Members)
        {
            if (member.FrameBytes >= 0)
            {
                known += member.FrameBytes;
                continue;
            }
            var index = unknown.FindIndex(u => u.TypeName == member.TypeName);
            if (index < 0)
            {
                unknown.Add((member.TypeName, 1));
            }
            else
            {
                unknown[index] = (member.TypeName, unknown[index].Count + 1);
            }
        }
        if (unknown.Count == 0)
        {
            if (known >= WideFrameBytes)
            {
                writer.Line($"{N.Helper}.EnsureStack();");
            }
            return;
        }
        var terms = unknown.Select(u => (u.Count == 1 ? "" : u.Count + " * ") + $"{N.Unsafe}.SizeOf<{u.TypeName}>()");
        writer.Line($"if ({known} + {string.Join(" + ", terms)} >= {WideFrameBytes}) {N.Helper}.EnsureStack();");
    }

    // construction core: read into locals, then invoke the matched constructor and assign the rest through an object
    // initializer (which is how init-only members are reachable). Leaves `constructed` in scope for the caller to
    // consume.
    static void EmitConstructCore(CodeWriter writer, ObjectModel model)
    {
        foreach (var member in model.Members)
        {
            if (!IsSkippedOnConstruction(member))
            {
                writer.Line($"{member.TypeName} v_{member.Id} = default!;");
            }
            if (TracksPresence(member))
            {
                writer.Line($"bool has_{member.Id} = false;");
            }
        }
        writer.Line("state.Enter();");
        EmitWideFrameProbe(writer, model);
        writer.Line();
        EmitReadLoop(writer, model, EmitLocalRead);
        writer.Line("state.Exit();");

        var arguments = new string[model.ConstructorParameterCount];
        var initializers = new List<string>();
        var shadowedAssignments = new List<string>();
        foreach (var member in model.Members)
        {
            if (member.ConstructorParameterIndex >= 0)
            {
                var argument = member.ConstructorParameterTypeName is { } parameterType
                    ? $"({parameterType})v_{member.Id}"
                    : $"v_{member.Id}";
                // a parameter the payload did not carry (an older writer's shorter array, a map without the key) gets
                // its declared default, as it would from a C# caller that omits the argument; the reflection tier
                // passes ParameterInfo.DefaultValue the same way
                arguments[member.ConstructorParameterIndex] = member.ConstructorParameterDefault is { } declaredDefault
                    ? $"has_{member.Id} ? {argument} : {declaredDefault}"
                    : argument;
                if (member.HasRequiredModifier && !model.ConstructorSetsRequiredMembers && member.Setter != SetterKind.None)
                {
                    // the constructor consumes the value but does not declare [SetsRequiredMembers]: the compiler still
                    // demands an object initializer assignment for the required member (CS9035)
                    initializers.Add($"{Identifier(member.Name)} = v_{member.Id}");
                }
            }
            else if (IsAssignedWhenPresent(member))
            {
                // a plain-set member the payload did not carry (an older writer's shorter array, a map without the
                // key) keeps the value the constructor and its initializer gave it, the reflection tier's (and v3's)
                // behaviour; the shadowed case goes through the declarer cast, see below
                shadowedAssignments.Add($"if (has_{member.Id}) {MemberAccess(member, "constructed")} = v_{member.Id};");
            }
            else if (member.Setter != SetterKind.None)
            {
                // init-only and required members are reachable only through the object initializer, which cannot be
                // conditional: an absent one is assigned its default
                initializers.Add($"{Identifier(member.Name)} = v_{member.Id}");
            }
        }
        foreach (var required in model.RequiredDefaultedMembers)
        {
            if (!model.ConstructorSetsRequiredMembers)
            {
                // a keyed required member without a setter the generated code uses is here too: when the constructor
                // takes it, the initializer the compiler demands repeats the value it was given
                var bound = model.Members.AsArray().FirstOrDefault(m => m.Name == required.Name && m.ConstructorParameterIndex >= 0);
                initializers.Add($"{Identifier(required.Name)} = {(bound is null ? required.Expression : "v_" + bound.Id)}");
            }
        }
        if (model.UnknownMembersName is { } unknownName)
        {
            initializers.Add($"{Identifier(unknownName)} = unknownMembers");
        }
        var construction = $"var constructed = new {model.FullTypeName}({string.Join(", ", arguments)})";
        if (initializers.Count > 0)
        {
            writer.Line(construction);
            using (writer.OpenScope(closeSuffix: ";"))
            {
                foreach (var initializer in initializers)
                {
                    writer.Line($"{initializer},");
                }
            }
        }
        else
        {
            writer.Line(construction + ";");
        }
        foreach (var assignment in shadowedAssignments)
        {
            writer.Line(assignment);
        }
        EmitCallback(writer, model.OnAfterDeserialize, model, "constructed", "OnAfterDeserialize");
    }

    // populate paths assign unconditionally: null when nothing was captured,
    // so a reused instance never keeps a stale packet from a previous deserialization
    static void EmitUnknownMembersAssign(CodeWriter writer, ObjectModel model)
    {
        if (model.UnknownMembersName is { } unknownName)
        {
            writer.Line($"result.{Identifier(unknownName)} = unknownMembers;");
        }
    }

    static bool IsSkippedOnConstruction(MemberModel member) =>
        member.Setter == SetterKind.None && member.ConstructorParameterIndex < 0;

    // construction path: a plain-set member that is neither a constructor argument nor required is assigned after
    // construction, and only when the payload carried it (init-only and required members need the object initializer)
    static bool IsAssignedWhenPresent(MemberModel member) =>
        member.Setter == SetterKind.Set && member.ConstructorParameterIndex < 0 && !member.HasRequiredModifier;

    // members whose construction-path local needs a "the payload carried it" flag: the plain-set ones above, and a
    // constructor argument that falls back to its parameter's declared default
    static bool TracksPresence(MemberModel member) =>
        IsAssignedWhenPresent(member) || member.ConstructorParameterDefault is not null;

    static bool AnyRequired(ObjectModel model) => model.Members.AsArray().Any(static m => m.IsRequired);

    // `required` members the formatter never reads ([IgnoreMember], or the MessagePackUnknownMembers packet, which is
    // assigned after the read loop): the compiler still demands them in every `new` (CS9035), so they get their default
    static string RequiredDefaultsInitializer(ObjectModel model)
    {
        if (model.ConstructorSetsRequiredMembers)
        {
            return ""; // the parameterless constructor carries [SetsRequiredMembers]: it set them, and they stay
        }
        var parts = new List<string>();
        foreach (var required in model.RequiredDefaultedMembers)
        {
            parts.Add($"{Identifier(required.Name)} = {required.Expression}");
        }
        if (model.UnknownMembersRequired && model.UnknownMembersName is { } unknownName)
        {
            parts.Add($"{Identifier(unknownName)} = null");
        }
        return parts.Count == 0 ? "" : " { " + string.Join(", ", parts) + " }";
    }

    // a member gets a null check only where its value is actually observed: through the setter on the populate path,
    // through the local on the construction path, through the getter on serialization
    static bool NeedsNullCheckOnPopulate(MemberModel member) =>
        member.Direct == DirectKind.None && member.RejectsNullOnDeserialize && member.Setter == SetterKind.Set;

    // a directly read Nullable<T> member counts here: its local feeds a constructor parameter that may reject null (a
    // boxing `object` parameter), while a direct non-nullable primitive never holds null (the parser already left
    // those out)
    static bool NeedsNullCheckOnLocal(MemberModel member) =>
        (member.Direct == DirectKind.None || member.DirectNullable) && member.RejectsNullOnDeserialize && !IsSkippedOnConstruction(member);

    static bool NeedsNullCheckOnSerialize(MemberModel member) =>
        member.Direct == DirectKind.None && member.RejectsNullOnSerialize;

    static bool AnyDeserializeNullCheck(ObjectModel model) => model.UseConstruction
        ? model.Members.AsArray().Any(NeedsNullCheckOnLocal)
        : model.Members.AsArray().Any(NeedsNullCheckOnPopulate);

    static bool AnySerializeNullCheck(ObjectModel model) => model.Members.AsArray().Any(NeedsNullCheckOnSerialize);

    static bool AnyNullCheck(ObjectModel model) => AnyDeserializeNullCheck(model) || AnySerializeNullCheck(model);

    // populate path (the parameterless-settable shape): assign through the setter; a member without one skips its
    // payload (the reflection tier's relaxation for serialize-only members)
    static void EmitPopulateRead(CodeWriter writer, MemberModel member)
    {
        if (member.Setter != SetterKind.Set)
        {
            writer.Line("buffer.Skip();");
            return;
        }
        if (member.Direct == DirectKind.None)
        {
            if (member.IsString)
            {
                // the stock formatter's read is exactly buffer.ReadString(): the member's current value only matters to
                // a chain-supplied formatter, which gets it through the else branch
                using (writer.Block($"if ({IsStockString(member)})"))
                {
                    if (NeedsNullCheckOnPopulate(member))
                    {
                        writer.Line("var v = buffer.ReadString();");
                        writer.Line($"if (validateNull && v is null) {{ ThrowNullValueForNonNullableMember(\"{member.Name}\"); }}");
                        writer.Line($"{MemberAccess(member, "result")} = v;");
                    }
                    else
                    {
                        writer.Line($"{MemberAccess(member, "result")} = buffer.ReadString();");
                    }
                }
                using (writer.Block("else"))
                {
                    EmitFormatterPopulate(writer, member);
                }
                return;
            }
            using (writer.OpenScope())
            {
                EmitFormatterPopulate(writer, member);
            }
            return;
        }
        writer.Line(member.DirectNullable
            ? $"{MemberAccess(member, "result")} = buffer.{NullableReader(member.Direct)}();"
            : $"{MemberAccess(member, "result")} = buffer.{Reader(member.Direct)}();");
    }

    static void EmitFormatterPopulate(CodeWriter writer, MemberModel member)
    {
        writer.Line($"{(member.IsDynamic ? "object?" : "var")} v = {MemberAccess(member, "result")};");
        writer.Line($"f_{member.Id}.Deserialize(ref buffer, ref state, ref v);");
        if (NeedsNullCheckOnPopulate(member))
        {
            writer.Line($"if (validateNull && v is null) {{ ThrowNullValueForNonNullableMember(\"{member.Name}\"); }}");
        }
        writer.Line($"{MemberAccess(member, "result")} = v;");
    }

    // a sealed type test on the existing field: no extra state, and on a hit the call is direct (inlinable) on every
    // code generator, PGO or not (see DirectKind)
    static string IsStockString(MemberModel member) => $"f_{member.Id} is {N.StringFormatter}<TWriteBuffer, TReadBuffer>";

    static void EmitLocalRead(CodeWriter writer, MemberModel member)
    {
        if (IsSkippedOnConstruction(member))
        {
            writer.Line("buffer.Skip();");
            return;
        }
        if (member.Direct == DirectKind.None && member.IsString)
        {
            using (writer.Block($"if ({IsStockString(member)})"))
            {
                writer.Line($"v_{member.Id} = buffer.ReadString();");
            }
            using (writer.Block("else"))
            {
                writer.Line($"f_{member.Id}.Deserialize(ref buffer, ref state, ref v_{member.Id});");
            }
        }
        else
        {
            writer.Line(member.Direct == DirectKind.None
                ? $"f_{member.Id}.Deserialize(ref buffer, ref state, ref v_{member.Id});"
                : member.DirectNullable
                    ? $"v_{member.Id} = buffer.{NullableReader(member.Direct)}();"
                    : $"v_{member.Id} = buffer.{Reader(member.Direct)}();");
        }
        if (TracksPresence(member))
        {
            writer.Line($"has_{member.Id} = true;");
        }
        if (NeedsNullCheckOnLocal(member))
        {
            writer.Line($"if (validateNull && v_{member.Id} is null) {{ ThrowNullValueForNonNullableMember(\"{member.Name}\"); }}");
        }
    }

    // the nil-or-value reader of a Nullable<primitive> member (ReadBufferExtensions.ReadNullableInt32 and its siblings,
    // one per DirectKind): the same result as `TryReadNil() ? null : ReadX()`, which is what this emitted before
    static string NullableReader(DirectKind direct) => "ReadNullable" + Reader(direct).Substring("Read".Length);

    static string Reader(DirectKind direct) => direct switch
    {
        DirectKind.Int32 => "ReadInt32",
        DirectKind.UInt32 => "ReadUInt32",
        DirectKind.Int64 => "ReadInt64",
        DirectKind.UInt64 => "ReadUInt64",
        DirectKind.Int16 => "ReadInt16",
        DirectKind.UInt16 => "ReadUInt16",
        DirectKind.Byte => "ReadByte",
        DirectKind.SByte => "ReadSByte",
        DirectKind.Boolean => "ReadBoolean",
        DirectKind.Char => "ReadChar",
        DirectKind.Single => "ReadSingle",
        DirectKind.Double => "ReadDouble",
        _ => throw new InvalidOperationException(),
    };

    static void EmitReadLoop(CodeWriter writer, ObjectModel model, Action<CodeWriter, MemberModel> emitMemberRead)
    {
        if (model.UnknownMembersName is not null)
        {
            writer.Line("MessagePackUnknownMembers? unknownMembers = null;");
        }
        if (!model.IsStringKey)
        {
            writer.Line("var count = buffer.ReadArrayHeader(ref state);");
            using (writer.Block("for (int i = 0; i < count; i++)"))
            using (writer.Block("switch (i)"))
            {
                foreach (var member in model.Members)
                {
                    writer.Line($"case {member.IntKey}:");
                    writer.Indent();
                    emitMemberRead(writer, member);
                    writer.Line("break;");
                    writer.Unindent();
                }
                writer.Line("default:");
                writer.Indent();
                if (model.UnknownMembersName is not null)
                {
                    using (writer.Block($"if (i > {model.MaxIntKey.ToString(System.Globalization.CultureInfo.InvariantCulture)})")) // -1 for a type with no keyed member: the current culture may spell the sign U+2212
                    {
                        writer.Line("buffer.CaptureUnknownIntKeyed(ref unknownMembers, i);");
                    }
                    using (writer.Block("else"))
                    {
                        // key hole: nil is the padding serialize regenerates and is not captured (the type's own
                        // payloads stay packet-free); anything else is a wider writer's value at a key this schema
                        // retired by deleting the member, held for replay at the same index
                        writer.Line("buffer.CaptureUnknownIntKeyedHole(ref unknownMembers, i);");
                    }
                }
                else
                {
                    writer.Line("buffer.Skip(); // version tolerance: unknown trailing member");
                }
                writer.Line("break;");
                writer.Unindent();
            }
            if (AnyRequired(model))
            {
                // presence in the array form is positional: every required key must lie below count (an explicit nil
                // slot counts as present; nil values are the nullable check's business)
                var requiredCount = model.Members.AsArray().Where(static m => m.IsRequired).Max(static m => m.IntKey) + 1;
                using (writer.Block($"if (validateRequired && count < {requiredCount})"))
                {
                    writer.Line("ThrowMissingRequiredMember(count);");
                }
            }
            writer.Line();
            return;
        }

        writer.Line("var count = buffer.ReadMapHeader(ref state);");
        // duplicate map keys are data errors (same policy as the dictionary formatters);
        // the member index is a compile-time constant, so the common
        // <=64-member case is a constant bitmask test and or. The wide tier (>64)
        // is Span-typed either way: stackalloc up to 256 members (the added recursion-frame cost stays within the
        // method's own frame order; MaxDepth bounds recursion), heap array beyond.
        // The stackalloc gets an explicit Clear() instead of relying on locals-init zeroing,
        // generated code compiles into the user's assembly, where a module-level [SkipLocalsInit] would otherwise hand
        // the tracker garbage and fail legitimate payloads as duplicate keys.
        var wideMemberTable = model.Members.Length > 64;
        if (model.Members.Length == 0)
        {
            // an unknown-members-only type has no key to mark: no ledger (an unused local would warn CS0219 in the
            // user's assembly)
        }
        else if (wideMemberTable && model.Members.Length <= StackallocSeenMembersLimit)
        {
            writer.Line($"global::System.Span<bool> seenMembers = stackalloc bool[{model.Members.Length}];");
            writer.Line("seenMembers.Clear();");
        }
        else if (wideMemberTable)
        {
            writer.Line($"global::System.Span<bool> seenMembers = new bool[{model.Members.Length}];");
        }
        else
        {
            writer.Line("ulong seenMembers = 0;");
        }
        // the emitted key loop compares utf8 in place before Advance (the span may alias a pooled stitch buffer),
        // and TryGetSpan false = truncated key payload: the domain exception is thrown from the generated code
        // (through the shared SourceGeneratorHelper thrower), the foundation never throws for truncation
        using (writer.Block("for (int i = 0; i < count; i++)"))
        {
            writer.Line("var byteCount = buffer.ReadStringHeader();");
            writer.Line($"if (!buffer.TryGetSpan(byteCount, out var key)) {N.Helper}.ThrowUnexpectedEndOfMapKey();");
            writer.Line("key = key.Slice(0, byteCount);");
            writer.Line();

            EmitStringKeyAutomata(writer, model, wideMemberTable, emitMemberRead);
            writer.Line();
            EmitLegacyKeyAliases(writer, model, wideMemberTable, emitMemberRead);
            if (model.UnknownMembersName is not null)
            {
                // key is still in place (pre-Advance): the capture copies it before the window can be recycled,
                // then consumes the value verbatim
                writer.Line("buffer.CaptureUnknownStringKeyed(ref unknownMembers, key);");
            }
            else
            {
                writer.Line("buffer.Advance(byteCount);");
                writer.Line("buffer.Skip(); // version tolerance: unknown key's value");
            }
        }
        if (AnyRequired(model))
        {
            var requiredIndexes = RequiredMemberIndexes(model);
            if (wideMemberTable)
            {
                var anyMissing = string.Join(" || ", requiredIndexes.Select(static i => $"!seenMembers[{i}]"));
                using (writer.Block($"if (validateRequired && ({anyMissing}))"))
                {
                    writer.Line("ThrowMissingRequiredMember(seenMembers);");
                }
            }
            else
            {
                var mask = RequiredMask(requiredIndexes);
                using (writer.Block($"if (validateRequired && (seenMembers & {mask}) != {mask})"))
                {
                    writer.Line("ThrowMissingRequiredMember(seenMembers);");
                }
            }
        }
        writer.Line();
    }

    // Length-first embedded automata for the string-key match (MapKeyMatchBenchmark,
    // 16 members: 1.20ns/key in-order vs 3.87 for the SequenceEqual chain). The root switch pins the key length,
    // so every compare is an exact-width little-endian constant (the JIT only unrolls SequenceEqual for literals <= 8
    // bytes; longer keys were paying real calls), lengths absent from the member set reject with zero compares,
    // and chunk-first automata lose on tail composition (measured 1.91).
    // A declaration-order hint was also measured and refuted: its dispatch costs as much as the length switch it tries
    // to skip. A matched leaf runs its member read and continues the key loop;
    // every fall-through path reaches the caller's unknown-key skip.
    static void EmitStringKeyAutomata(CodeWriter writer, ObjectModel model, bool wideMemberTable, Action<CodeWriter, MemberModel> emitMemberRead)
    {
        // first declaration wins on duplicate keys, mirroring the old first-match chain
        var entries = new List<(MemberModel Member, int Index, byte[] Utf8)>();
        var seenKeys = new HashSet<string>();
        for (int index = 0; index < model.Members.Length; index++)
        {
            var member = model.Members[index];
            if (seenKeys.Add(member.StringKey))
            {
                entries.Add((member, index, Encoding.UTF8.GetBytes(member.StringKey)));
            }
        }
        if (entries.Count == 0)
        {
            return; // memberless map type: every key takes the unknown-key skip
        }

        using (writer.Block("switch (byteCount)"))
        {
            foreach (var bucket in entries.GroupBy(static e => e.Utf8.Length).OrderBy(static g => g.Key))
            {
                writer.Line($"case {bucket.Key}:");
                writer.Indent();
                EmitLengthBucket(writer, [.. bucket], bucket.Key, wideMemberTable, emitMemberRead);
                writer.Unindent();
            }
        }
    }

    // v3's spelling of a key qualified by a generic declaring type (see MemberModel.LegacyKeyPrefix): matched by its
    // invariant ends after the exact automata missed, before the key is treated as unknown
    static void EmitLegacyKeyAliases(CodeWriter writer, ObjectModel model, bool wideMemberTable, Action<CodeWriter, MemberModel> emitMemberRead)
    {
        for (int index = 0; index < model.Members.Length; index++)
        {
            var member = model.Members[index];
            if (member.LegacyKeyPrefix is null || member.LegacyKeySuffix is null)
            {
                continue;
            }
            var prefix = Encoding.UTF8.GetBytes(member.LegacyKeyPrefix);
            var suffix = Encoding.UTF8.GetBytes(member.LegacyKeySuffix);
            static string Bytes(byte[] utf8) => "new byte[] { " + string.Join(", ", utf8.Select(static b => $"0x{b:x2}")) + " }";
            using (writer.Block($"if (byteCount > {prefix.Length + suffix.Length} && global::System.MemoryExtensions.StartsWith(key, {Bytes(prefix)}) && global::System.MemoryExtensions.EndsWith(key, {Bytes(suffix)})) // v3: \"{Escape(member.LegacyKeyPrefix)}...{Escape(member.LegacyKeySuffix)}\""))
            {
                EmitKeyLeaf(writer, member, index, wideMemberTable, emitMemberRead);
            }
        }
    }

    static void EmitLengthBucket(CodeWriter writer, (MemberModel Member, int Index, byte[] Utf8)[] bucket, int length, bool wideMemberTable, Action<CodeWriter, MemberModel> emitMemberRead)
    {
        var reads = PlanKeyReads(length);

        if (bucket.Length == 1)
        {
            var (member, index, utf8) = bucket[0];
            if (reads.Count == 0)
            {
                // the empty key: the length alone identifies it, the leaf's continue ends the case
                EmitKeyLeaf(writer, member, index, wideMemberTable, emitMemberRead);
                return;
            }
            using (writer.Block($"if ({KeyCondition(utf8, reads, 0)}) // \"{Escape(member.StringKey)}\""))
            {
                EmitKeyLeaf(writer, member, index, wideMemberTable, emitMemberRead);
            }
            writer.Line("break;");
            return;
        }

        // several members share this length: discriminate on the first chunk, compare the rest inside
        var (offset0, width0) = reads[0];
        using (writer.Block($"switch ({KeyReadExpr(offset0, width0)})"))
        {
            foreach (var group in bucket.GroupBy(e => KeyConst(e.Utf8, offset0, width0)))
            {
                writer.Line($"case {KeyConstLiteral(group.Key, width0)}:");
                writer.Indent();
                var closed = false;
                foreach (var (member, index, utf8) in group)
                {
                    if (reads.Count == 1)
                    {
                        // one full-width read is the whole key: distinct members cannot share it,
                        // the leaf's continue ends the case
                        writer.Line($"// \"{Escape(member.StringKey)}\"");
                        EmitKeyLeaf(writer, member, index, wideMemberTable, emitMemberRead);
                        closed = true;
                    }
                    else
                    {
                        using (writer.Block($"if ({KeyCondition(utf8, reads, 1)}) // \"{Escape(member.StringKey)}\""))
                        {
                            EmitKeyLeaf(writer, member, index, wideMemberTable, emitMemberRead);
                        }
                    }
                }
                if (!closed)
                {
                    writer.Line("break;");
                }
                writer.Unindent();
            }
        }
        writer.Line("break;");
    }

    static void EmitKeyLeaf(CodeWriter writer, MemberModel member, int memberIndex, bool wideMemberTable, Action<CodeWriter, MemberModel> emitMemberRead)
    {
        writer.Line("buffer.Advance(byteCount);");
        if (wideMemberTable)
        {
            writer.Line($"if (seenMembers[{memberIndex}]) {N.Helper}.ThrowDuplicateMapKey();");
            writer.Line($"seenMembers[{memberIndex}] = true;");
        }
        else
        {
            writer.Line($"if ((seenMembers & (1UL << {memberIndex})) != 0) {N.Helper}.ThrowDuplicateMapKey();");
            writer.Line($"seenMembers |= 1UL << {memberIndex};");
        }
        emitMemberRead(writer, member);
        writer.Line("continue;");
    }

    // constant-width reads covering [0, length): the widest fitting width strides forward,
    // an overlapped tail read finishes the remainder. Overlap never leaves the key (the span is sliced to exactly
    // byteCount), and full coverage means equal reads imply equal keys.
    static List<(int Offset, int Width)> PlanKeyReads(int length)
    {
        var reads = new List<(int Offset, int Width)>();
        if (length == 0)
        {
            return reads;
        }
        int width = length >= 8 ? 8 : length >= 4 ? 4 : length >= 2 ? 2 : 1;
        int offset = 0;
        for (; offset + width <= length; offset += width)
        {
            reads.Add((offset, width));
        }
        if (offset < length)
        {
            reads.Add((length - width, width));
        }
        return reads;
    }

    // two or more remaining reads fold into one zero test, ((a ^ C1) | (b ^ C2) | ...) == 0: one branch instead of an
    // && chain's one per read (MapKeyCompareFoldBenchmark: 0.92x on 19-26 byte keys, never slower, near-miss keys
    // included). Every read of a key shares one width; a ushort xor promotes to int, so it is cast back to uint.
    static string KeyCondition(byte[] utf8, List<(int Offset, int Width)> reads, int fromRead)
    {
        var rest = reads.Skip(fromRead).ToList();
        if (rest.Count == 1)
        {
            var (offset, width) = rest[0];
            return $"{KeyReadExpr(offset, width)} == {KeyConstLiteral(KeyConst(utf8, offset, width), width)}";
        }
        var cast = rest[0].Width == 2 ? "(uint)" : "";
        return "(" + string.Join(" | ", rest.Select(r => $"{cast}({KeyReadExpr(r.Offset, r.Width)} ^ {KeyConstLiteral(KeyConst(utf8, r.Offset, r.Width), r.Width)})")) + ") == 0";
    }

    static ulong KeyConst(byte[] utf8, int offset, int width)
    {
        ulong value = 0;
        for (int i = 0; i < width; i++)
        {
            value |= (ulong)utf8[offset + i] << (8 * i);
        }
        return value;
    }

    static string KeyReadExpr(int offset, int width)
    {
        var span = offset == 0 ? "key" : $"key.Slice({offset})";
        return width switch
        {
            8 => $"{N.BinaryPrimitives}.ReadUInt64LittleEndian({span})",
            4 => $"{N.BinaryPrimitives}.ReadUInt32LittleEndian({span})",
            2 => $"{N.BinaryPrimitives}.ReadUInt16LittleEndian({span})",
            _ => $"key[{offset}]",
        };
    }

    static string KeyConstLiteral(ulong value, int width) => width switch
    {
        8 => $"0x{value:x16}UL",
        4 => $"0x{value:x8}U",
        2 => $"0x{value:x4}",
        _ => $"0x{value:x2}",
    };

    // positions inside model.Members: the same indexing the seenMembers ledger uses
    static int[] RequiredMemberIndexes(ObjectModel model)
    {
        var indexes = new List<int>();
        for (int i = 0; i < model.Members.Length; i++)
        {
            if (model.Members[i].IsRequired)
            {
                indexes.Add(i);
            }
        }
        return [.. indexes];
    }

    static string RequiredMask(int[] requiredIndexes)
    {
        ulong mask = 0;
        foreach (var index in requiredIndexes)
        {
            mask |= 1UL << index;
        }
        return $"0x{mask:x}UL";
    }

    // the helpers are cold by design: one method per formatter names the first missing /null member,
    // so the hot loop carries only a flag test and a call
    static void EmitRequiredThrowHelper(CodeWriter writer, ObjectModel model)
    {
        writer.Line(N.NoInlining);
        string selector;
        if (!model.IsStringKey)
        {
            writer.Line("static void ThrowMissingRequiredMember(int count)");
            var ordered = model.Members.AsArray().Where(static m => m.IsRequired).OrderBy(static m => m.IntKey).ToArray();
            selector = BuildMemberSelector(ordered, static m => $"count <= {m.IntKey}");
        }
        else
        {
            var requiredIndexes = RequiredMemberIndexes(model);
            var required = requiredIndexes.Select(i => (Index: i, Member: model.Members[i])).ToArray();
            if (model.Members.Length > 64)
            {
                writer.Line("static void ThrowMissingRequiredMember(global::System.ReadOnlySpan<bool> seenMembers)");
                selector = BuildMemberSelector(required, static r => $"!seenMembers[{r.Index}]", static r => r.Member);
            }
            else
            {
                writer.Line("static void ThrowMissingRequiredMember(ulong seenMembers)");
                selector = BuildMemberSelector(required, static r => $"(seenMembers & 0x{1UL << r.Index:x}UL) == 0", static r => r.Member);
            }
        }
        using (writer.OpenScope())
        {
            writer.Line($"var member = {selector};");
            writer.Line($"throw new {N.Exception}(\"Required member '\" + member + \"' of '{model.FullTypeName}' is missing from the payload (required member validation, MessagePackFormatterResolver validateRequiredMembers, on by default)\");");
        }
    }

    static string BuildMemberSelector(MemberModel[] members, Func<MemberModel, string> condition) =>
        BuildMemberSelector(members, condition, static m => m);

    // conditional chain naming the first missing member; the last candidate needs no condition because the helper only
    // runs when at least one is missing
    static string BuildMemberSelector<TItem>(TItem[] items, Func<TItem, string> condition, Func<TItem, MemberModel> member)
    {
        var parts = new List<string>();
        for (int i = 0; i < items.Length - 1; i++)
        {
            parts.Add($"{condition(items[i])} ? \"{member(items[i]).Name}\" :");
        }
        parts.Add($"\"{member(items[items.Length - 1]).Name}\"");
        return string.Join(" ", parts);
    }

    static void EmitNullThrowHelper(CodeWriter writer, ObjectModel model)
    {
        writer.Line(N.NoInlining);
        writer.Line("static void ThrowNullValueForNonNullableMember(string member)");
        using (writer.OpenScope())
        {
            writer.Line($"throw new {N.Exception}(\"Member '\" + member + \"' of '{model.FullTypeName}' is declared non-nullable but the payload contains nil (nullable annotation validation, MessagePackFormatterResolver validateNullableAnnotations, on by default)\");");
        }
    }

    static void EmitSerializeNullThrowHelper(CodeWriter writer, ObjectModel model)
    {
        writer.Line(N.NoInlining);
        writer.Line("static void ThrowNullValueForNonNullableMemberOnSerialize(string member)");
        using (writer.OpenScope())
        {
            writer.Line($"throw new {N.Exception}(\"Member '\" + member + \"' of '{model.FullTypeName}' is declared non-nullable but its value is null (nullable annotation validation, MessagePackFormatterResolver validateNullableAnnotations, on by default)\");");
        }
    }

    static void EmitCallback(CodeWriter writer, CallbackStyle style, ObjectModel model, string target, string method)
    {
        switch (style)
        {
            case CallbackStyle.None:
                return;
            case CallbackStyle.Direct:
                writer.Line($"{target}.{method}();");
                return;
            default:
                if (model.IsValueType)
                {
                    // explicit implementation on a struct: the helper's constrained call dispatches on the local's
                    // address, no box, mutations land in place
                    writer.Line($"global::MessagePack.SourceGeneratorHelper.{method}(ref {target});");
                }
                else
                {
                    writer.Line($"((global::MessagePack.IMessagePackSerializationCallbackReceiver){target}).{method}();");
                }
                return;
        }
    }

    // msgpack str token (smallest header + utf8 payload) pre-encoded at generator time
    static byte[] EncodeStringKeyBlob(string key)
    {
        var utf8 = Encoding.UTF8.GetBytes(key);
        var n = utf8.Length;
        byte[] header = n switch
        {
            <= 31 => [(byte)(0xa0 | n)],
            <= byte.MaxValue => [0xd9, (byte)n],
            <= ushort.MaxValue => [0xda, (byte)(n >> 8), (byte)n],
            _ => [0xdb, (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n],
        };
        var blob = new byte[header.Length + n];
        header.CopyTo(blob, 0);
        utf8.CopyTo(blob, header.Length);
        return blob;
    }

    static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\0': builder.Append("\\0"); break;
                default:
                    if (char.IsControl(c) || c is '\u2028' or '\u2029')
                    {
                        // C# ends a line at U+0085, U+2028 and U+2029 as well: written raw into the comment that carries
                        // the key, the rest of that comment would become code
                        builder.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                    {
                        builder.Append(c);
                    }
                    break;
            }
        }
        return builder.ToString();
    }
}
