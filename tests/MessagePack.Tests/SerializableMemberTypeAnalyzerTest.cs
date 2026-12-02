using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using MessagePack.SourceGenerator.Analyzers;

namespace MessagePack.Tests;

// MsgPack101 against the REAL MessagePack surface (not stubs): the analyzer's serializable
// set is harvested from the referenced assembly's IMessagePackFormatter implementations,
// so these tests double as a check that the harvest understands the actual formatter
// shapes (closed BCL formatters, generic collection patterns, array ranks, Nullable).
public class SerializableMemberTypeAnalyzerTest
{
    static Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source) =>
        AnalyzerTestHost.RunAnalyzerAsync(new SerializableMemberTypeAnalyzer(), source);

    [Fact]
    public async Task UnannotatedMemberType_Reports()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Plain Value { get; set; }
            }
            public class Plain { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Contains("Plain", diagnostic.GetMessage());
        Assert.Contains("Holder.Value", diagnostic.GetMessage());
    }

    // the analyzer looks only at what the generator serializes: a [NonSerialized] field and, in map-by-name mode,
    // a getter-only member no constructor consumes are left out of the model and must not be reported
    [Fact]
    public async Task MembersTheGeneratorSkips_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System;
            using MessagePack;
            [MessagePackObject(true)]
            public class Holder
            {
                public int Id { get; set; }
                [NonSerialized] public Action Handler;
                public Action Computed => Handler;
            }
            """);
        Assert.Empty(diagnostics.Select(static d => d.GetMessage()));

        // while a getter-only member a constructor consumes is still part of the map, and is reported
        var consumed = await RunAnalyzerAsync("""
            using System;
            using MessagePack;
            [MessagePackObject(true)]
            public class Holder
            {
                public Holder(Action computed) { Computed = computed; }
                public Action Computed { get; }
            }
            """);
        Assert.Single(consumed);

        // a NON-public constructor is not matched by the parser (without AllowPrivate), so it keeps nothing in the map
        var hidden = await RunAnalyzerAsync("""
            using System;
            using MessagePack;
            [MessagePackObject(true)]
            public class Holder
            {
                public Holder() { }
                private Holder(Action computed) { Computed = computed; }
                public Action Computed { get; }
            }
            """);
        Assert.Empty(hidden.Select(static d => d.GetMessage()));
    }

    [Fact]
    public async Task BuiltInAndCollectionMembers_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System;
            using System.Collections.Generic;
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int I { get; set; }
                [Key(1)] public string S { get; set; }
                [Key(2)] public DateTime Stamp { get; set; }
                [Key(3)] public Guid Id { get; set; }
                [Key(4)] public int[] Array1 { get; set; }
                [Key(5)] public double[,] Array2 { get; set; }
                [Key(6)] public List<string> List { get; set; }
                [Key(7)] public Dictionary<string, List<int>> Map { get; set; }
                [Key(8)] public DayOfWeek Enum { get; set; }
                [Key(9)] public int? MaybeInt { get; set; }
                [Key(10)] public DayOfWeek? MaybeEnum { get; set; }
                [Key(11)] public (int, string) Pair { get; set; }
                [Key(12)] public KeyValuePair<string, decimal> Kv { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AnnotatedAndUnionMemberTypes_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Child Child { get; set; }
                [Key(1)] public IShape Shape { get; set; }
            }
            [MessagePackObject]
            public class Child
            {
                [Key(0)] public int X { get; set; }
            }
            [MessagePackObject]
            [UnionTag(typeof(Circle), 0)]
            public interface IShape { }
            [MessagePackObject]
            public class Circle : IShape
            {
                [Key(0)] public double R { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task GenericBinding_ReportsTheInnerType()
    {
        // List<Plain> is structurally served by ListFormatter; the WILDCARD binding is
        // what fails, and the message must name the inner type
        var diagnostics = await RunAnalyzerAsync("""
            using System.Collections.Generic;
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public List<Plain> Values { get; set; }
            }
            public class Plain { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'Plain'", diagnostic.GetMessage());
    }

    [Fact]
    public async Task UnannotatedSerializePayload_ReportsUsageSite()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            public static class Caller
            {
                public static byte[] Run() => MessagePackSerializer.Serialize(new Plain());
            }
            public class Plain { public int X { get; set; } }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.UsageDiagnosticId, diagnostic.Id);
        Assert.Contains("Plain", diagnostic.GetMessage());
        Assert.Contains("Serialize", diagnostic.GetMessage());
    }

    [Fact]
    public async Task AnnotatedAndCollectionPayloads_SilentAtUsageSites()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System.Collections.Generic;
            using MessagePack;
            public static class Caller
            {
                public static void Run()
                {
                    MessagePackSerializer.Serialize(new Annotated());
                    MessagePackSerializer.Serialize(new List<int> { 1 });
                    MessagePackSerializer.Deserialize<Annotated>(System.Array.Empty<byte>());
                }
            }
            [MessagePackObject]
            public class Annotated { [Key(0)] public int X { get; set; } }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task CustomOptionsPayload_Silent()
    {
        // a custom options argument swaps in its own resolver chain (contractless etc.),
        // which the analyzer cannot see into — the call site is out of MsgPack108's scope
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            public static class Caller
            {
                static MessagePackSerializerOptions custom = null!;
                public static void Run()
                {
                    MessagePackSerializer.Serialize(new Plain(), custom);
                    MessagePackSerializer.Deserialize<Plain>(System.Array.Empty<byte>(), custom);
                }
            }
            public class Plain { public int X { get; set; } }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task ExplicitDefaultOptionsPayload_Reports()
    {
        // spelling out MessagePackSerializerOptions.Default IS the default chain — the
        // check the analyzer models — so the warning stays
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            public static class Caller
            {
                public static byte[] Run() => MessagePackSerializer.Serialize(new Plain(), MessagePackSerializerOptions.Default);
            }
            public class Plain { public int X { get; set; } }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.UsageDiagnosticId, diagnostic.Id);
    }

    [Fact]
    public async Task CollectionPayloadWithUnannotatedElement_ReportsTheElement()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System.Collections.Generic;
            using MessagePack;
            public static class Caller
            {
                public static byte[] Run() => MessagePackSerializer.Serialize(new List<Plain>());
            }
            public class Plain { public int X { get; set; } }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.UsageDiagnosticId, diagnostic.Id);
        Assert.Contains("'Plain'", diagnostic.GetMessage());
    }

    [Fact]
    public async Task DataContractMemberType_Silent()
    {
        // [DataContract] types are served by the Default chain's reflection tail
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            using System.Runtime.Serialization;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Contracted Value { get; set; }
            }
            [DataContract]
            public class Contracted
            {
                [DataMember(Order = 0)] public int X { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task KnownType_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [assembly: MessagePackKnownType(typeof(Plain))]
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Plain Value { get; set; }
            }
            public class Plain { }
            """);
        Assert.Empty(diagnostics);
    }

    // issue 2324: the known-type harvest walks every assembly attribute, and one that is not the analyzer's
    // may take an array (a `params string[]` constructor), whose TypedConstant.Value throws. The analyzer went
    // down with AD0001 for the whole compilation; the declaration next to it must still be honoured
    [Fact]
    public async Task AssemblyAttributeTakingAnArray_HarvestGoesOn()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System;
            using MessagePack;
            [assembly: Labels("x", "y")]
            [assembly: MessagePackKnownType(typeof(Known))]
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Known Declared { get; set; }
                [Key(1)] public Plain Undeclared { get; set; }
            }
            public class Known { }
            public class Plain { }
            [AttributeUsage(AttributeTargets.Assembly)]
            public sealed class LabelsAttribute : Attribute
            {
                public LabelsAttribute(params string[] labels) { }
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Contains("Holder.Undeclared", diagnostic.GetMessage());
    }

    // the same attribute on a REFERENCED assembly (read back from metadata): the harvest visits every reference
    [Fact]
    public async Task ReferencedAssemblyAttributeTakingAnArray_HarvestGoesOn()
    {
        var library = AnalyzerTestHost.CreateCompilation("""
            using System;
            [assembly: Labels("x", "y")]
            [AttributeUsage(AttributeTargets.Assembly)]
            public sealed class LabelsAttribute : Attribute
            {
                public LabelsAttribute(params string[] labels) { }
            }
            """, "LabelledLibrary");
        using var image = new MemoryStream();
        Assert.True(library.Emit(image).Success);

        var compilation = AnalyzerTestHost.CreateCompilation("""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Plain Value { get; set; }
            }
            public class Plain { }
            """).AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var diagnostics = await compilation.WithAnalyzers([new SerializableMemberTypeAnalyzer()]).GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, diagnostic.Id);
        Assert.Contains("Holder.Value", diagnostic.GetMessage());
    }

    [Fact]
    public async Task MemberLevelFormatterOverride_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)]
                [MessagePackFormatter(typeof(object))]
                public Plain Value { get; set; }
            }
            public class Plain { }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task CustomFormatterInTheSameAssembly_Silent()
    {
        // a hand-written formatter is harvested from the user's own compilation, no
        // declaration needed
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            using SerializerFoundation;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Plain Value { get; set; }
            }
            public class Plain { }
            public sealed class PlainFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, Plain>
                where TWriteBuffer : struct, IWriteBuffer
                where TReadBuffer : struct, IReadBuffer
            {
                public void Initialize(MessagePackFormatterResolver resolver) { }
                public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, Plain value) { }
                public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref Plain value) { }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task UnionSubtypeWithoutAnnotation_Reports()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [MessagePackObject]
            [UnionTag(typeof(BareShape), 0)]
            public interface IShape { }
            public class BareShape : IShape { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("BareShape", diagnostic.GetMessage());
        Assert.Contains("[UnionTag]", diagnostic.GetMessage());
    }

    [Fact]
    public async Task IgnoredAndUnkeyedMembers_NotChecked()
    {
        // [IgnoreMember] never rides the wire; delegates would otherwise be an easy hit
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public int X { get; set; }
                [IgnoreMember] public System.Action Callback { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    // The library ships formatters for these four, but no default chain composes them (ExtendedFormatterTests pins the
    // run-time refusal): a member of one fails under MessagePackSerializerOptions.Default like any unserved type.
    [Theory]
    [InlineData("System.Globalization.CultureInfo", "CultureInfoFormatterFactory")]
    [InlineData("System.TimeZoneInfo", "TimeZoneInfoFormatterFactory")]
    [InlineData("System.Type", "TypeFormatterFactory")]
    [InlineData("System.Dynamic.ExpandoObject", "ExpandoObjectFormatterFactory")]
    public async Task OptInFormatterTypes_Report_WithTheFactoryToCompose(string typeName, string factory)
    {
        var diagnostics = await RunAnalyzerAsync($$"""
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public {{typeName}} Value { get; set; }
                [Key(1)] public System.Collections.Generic.List<{{typeName}}> Values { get; set; }
            }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, diagnostic =>
        {
            Assert.Equal(SerializableMemberTypeAnalyzer.DiagnosticId, diagnostic.Id);
            Assert.Contains($"'{typeName}'", diagnostic.GetMessage());
            Assert.Contains($"new {factory}()", diagnostic.GetMessage());
            Assert.Contains("MessagePackKnownType(typeof(", diagnostic.GetMessage());
        });
    }

    [Fact]
    public async Task OptInFormatterType_AtTheUsageSite_Reports()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            public static class Program
            {
                public static byte[] Run() => MessagePackSerializer.Serialize(System.Globalization.CultureInfo.InvariantCulture);
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(SerializableMemberTypeAnalyzer.UsageDiagnosticId, diagnostic.Id);
        Assert.Contains("CultureInfoFormatterFactory", diagnostic.GetMessage());
    }

    [Fact]
    public async Task OptInFormatterType_DeclaredKnown_Silent()
    {
        // the opt-in factory is composed at run time, where the analyzer cannot see it: the declaration says so
        var diagnostics = await RunAnalyzerAsync("""
            using MessagePack;
            [assembly: MessagePackKnownType(typeof(System.Globalization.CultureInfo))]
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public System.Globalization.CultureInfo Value { get; set; }
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task OptInFormatterType_WithAFormatterOfTheUsersOwn_Silent()
    {
        // only the library's own pattern leaves the harvest
        var diagnostics = await RunAnalyzerAsync("""
            using System;
            using MessagePack;
            using SerializerFoundation;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public TimeZoneInfo Value { get; set; }
            }
            public sealed class ZoneFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, TimeZoneInfo>
                where TWriteBuffer : struct, IWriteBuffer
                where TReadBuffer : struct, IReadBuffer
            {
                public void Initialize(MessagePackFormatterResolver resolver) { }
                public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, TimeZoneInfo value) { }
                public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref TimeZoneInfo value) { }
            }
            """);
        Assert.Empty(diagnostics);
    }

    // Two collection types that hold each other, one of them over a type nothing serves. Whichever member the analyzer
    // looks at first, both are unserializable: the verdict on the inner one must not be what was assumed about the
    // outer one while it was still being decided.
    [Theory]
    [InlineData("Outer", "Inner")]
    [InlineData("Inner", "Outer")]
    public async Task MutuallyNestedCollections_SameVerdictInEitherOrder(string first, string second)
    {
        var diagnostics = await RunAnalyzerAsync($$"""
            using System.Collections.Generic;
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public {{first}} A { get; set; }
                [Key(1)] public {{second}} B { get; set; }
            }
            public class Outer : Dictionary<Inner, Plain> { }
            public class Inner : List<Outer> { }
            public class Plain { }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.A"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("Holder.B"));
    }

    [Fact]
    public async Task SelfReferencingCollection_Silent()
    {
        var diagnostics = await RunAnalyzerAsync("""
            using System.Collections.Generic;
            using MessagePack;
            [MessagePackObject]
            public class Holder
            {
                [Key(0)] public Tree Value { get; set; }
                [Key(1)] public Tree Again { get; set; }
            }
            public class Tree : List<Tree> { }
            """);
        Assert.Empty(diagnostics);
    }
}
