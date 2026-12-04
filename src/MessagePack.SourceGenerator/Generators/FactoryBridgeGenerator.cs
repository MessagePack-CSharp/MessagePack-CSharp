using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace MessagePack.SourceGenerator.Generators;

public sealed record FactoryBridgeModel(
    string? Namespace,
    EquatableArray<string> ContainingDeclarations,
    string TypeKeyword,
    string Name,
    EquatableArray<string> TypeParameterNames,
    string HintName)
{
    /// <summary>Set instead of an output when the shape cannot be generated; the output step reports it.</summary>
    public DiagnosticInfo? Diagnostic { get; init; }

    public static FactoryBridgeModel Refused(DiagnosticInfo diagnostic) =>
        new(null, new EquatableArray<string>([]), "", "", new EquatableArray<string>([]), "") { Diagnostic = diagnostic };
}

/// <summary>
/// Companion to the two-tier MessagePackFormatterFactory shape: the interface's only abstract member is the Type-based
/// CreateFormatter(writeBufferType, readBufferType, valueType), and mapping those Types back into generic construction
/// is pure boilerplate over the library's built-in buffer pairs. This generator emits that dispatch (see
/// <see cref="BufferPairs"/>) for every partial factory that implements the generic CreateFormatter&lt;TWriteBuffer,
/// TReadBuffer&gt; and has not written the Type-based overload itself,
/// so a factory author writes only the generic method plus the `partial` keyword.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class FactoryBridgeGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is TypeDeclarationSyntax { BaseList: not null } typeDeclaration &&
                    typeDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword),
                transform: static (ctx, cancellationToken) => Parse(ctx, cancellationToken))
            .Where(static model => model is not null);

        var belowFloor = LanguageGate.BelowFloor(context, models);
        // factories whose names differ only in case would add one hint twice (see HintNames)
        var caseTwins = HintNames.CaseTwins(models.Select(static (model, _) => model!.Diagnostic is null ? model.HintName : null));

        context.RegisterSourceOutput(models.Combine(belowFloor).Combine(caseTwins), static (spc, gated) =>
        {
            var (pair, twins) = gated;
            if (pair.Left!.Diagnostic is { } refused)
            {
                spc.ReportDiagnostic(refused.ToDiagnostic());
                return;
            }
            if (!pair.Right)
            {
                spc.AddSource(HintNames.Distinguish(pair.Left!.HintName, twins), EmitBridge(pair.Left!));
            }
        });
    }

    /// <summary>
    /// True when <paramref name="node"/> is the first partial declaration of <paramref name="symbol"/> (in source order)
    /// that carries a base list. The syntax predicates admit only declarations with a base list, so this is the one
    /// declaration per type that reaches the transform; a leading bare <c>partial class X { }</c> is not it.
    /// </summary>
    internal static bool IsFirstDeclarationWithBaseList(INamedTypeSymbol symbol, SyntaxNode node)
    {
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is not TypeDeclarationSyntax { BaseList: not null } declaration
                || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                continue;
            }
            return reference.SyntaxTree == node.SyntaxTree && reference.Span == node.Span;
        }
        return false;
    }

    static FactoryBridgeModel? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)context.Node, cancellationToken) is not INamedTypeSymbol symbol)
        {
            return null;
        }

        // one model per type, not per partial declaration: the first partial declaration that carries a base list
        // produces the output (the syntax predicate only admits those, so "first in source order" would drop a type
        // whose leading declaration is a bare `partial class X { }`)
        if (!IsFirstDeclarationWithBaseList(symbol, context.Node))
        {
            return null;
        }

        var factoryDefinition = context.SemanticModel.Compilation.GetTypeByMetadataName("MessagePack.MessagePackFormatterFactory");
        if (factoryDefinition is null)
        {
            return null;
        }
        var implementsFactory = false;
        for (var baseType = symbol.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(baseType, factoryDefinition))
            {
                implementsFactory = true;
                break;
            }
        }
        if (!implementsFactory)
        {
            return null;
        }

        // the dispatch delegates into the type's own generic CreateFormatter, require it,
        // and stand down when the author wrote the Type-based overload themselves
        var hasGeneric = false;
        foreach (var member in symbol.GetMembers("CreateFormatter"))
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }
            if (method.Arity == 2 && method.Parameters.Length == 1)
            {
                hasGeneric = true;
            }
            if (method.Arity == 0 && method.Parameters.Length == 3)
            {
                return null; // hand-written Type-based overload wins
            }
        }
        if (!hasGeneric)
        {
            return null;
        }

        if (!ObjectParser.IsPartialChain(symbol))
        {
            // the bridge re-declares every containing type as partial too: a non-partial one would be CS0260 inside the
            // generated file, so the fix is named here instead (MsgPack010's rule for AllowPrivate types)
            return FactoryBridgeModel.Refused(new DiagnosticInfo(Diagnostics.ContainingTypeNotPartial, $"'{symbol.ToDisplayString()}': every containing type must be partial for the generated factory bridge (the Type-based CreateFormatter overload); add the partial modifier to them.", LocationInfo.From(symbol)));
        }

        var containingDeclarations = new List<string>();
        var hintName = new StringBuilder();
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            containingDeclarations.Insert(0, $"partial {TypeKeyword(parent)} {ObjectParser.Identifier(parent.Name)}{TypeParameterList(parent)}");
            // the arity keeps Outer.X and Outer<T>.X apart, and '+' (the metadata nesting separator, which no
            // namespace can contain) keeps type Outer apart from namespace Outer_0; the same hint name would fail
            // AddSource with CS8785
            hintName.Insert(0, parent.Name + "_" + parent.Arity + "+");
        }
        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } containingNamespace)
        {
            hintName.Insert(0, containingNamespace.ToDisplayString(ObjectParser.MetadataNamespaceFormat) + "."); // unescaped: `@event` is not a legal hint name
        }
        hintName.Append(symbol.Name).Append('_').Append(symbol.Arity).Append(".FactoryBridge.g.cs");

        var typeParameterNames = new string[symbol.Arity];
        for (var i = 0; i < symbol.Arity; i++)
        {
            typeParameterNames[i] = ObjectParser.Identifier(symbol.TypeParameters[i].Name);
        }

        return new FactoryBridgeModel(
            symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            new EquatableArray<string>([.. containingDeclarations]),
            TypeKeyword(symbol),
            ObjectParser.Identifier(symbol.Name), // a legal type name can be a keyword (`class @event`)
            new EquatableArray<string>(typeParameterNames),
            hintName.ToString());
    }

    static string TypeKeyword(INamedTypeSymbol type) =>
        type.IsRecord
            ? (type.TypeKind == TypeKind.Struct ? "record struct" : "record")
            : type.TypeKind switch
            {
                TypeKind.Struct => "struct",
                TypeKind.Interface => "interface", // a nested factory / formatter inside a partial interface
                _ => "class",
            };

    static string TypeParameterList(INamedTypeSymbol type)
    {
        if (type.Arity == 0)
        {
            return "";
        }
        var names = new string[type.Arity];
        for (var i = 0; i < type.Arity; i++)
        {
            names[i] = ObjectParser.Identifier(type.TypeParameters[i].Name);
        }
        return $"<{string.Join(", ", names)}>";
    }

    static string EmitBridge(FactoryBridgeModel model)
    {
        var writer = CodeWriter.Rent();
        writer.FileHeader();

        var containers = new List<CodeWriter.BlockScope>();
        if (model.Namespace is not null)
        {
            containers.Add(writer.Block($"namespace {model.Namespace}"));
        }
        foreach (var containing in model.ContainingDeclarations)
        {
            containers.Add(writer.Block(containing));
        }

        var typeParameters = model.TypeParameterNames.Length == 0
            ? ""
            : $"<{string.Join(", ", model.TypeParameterNames.AsArray())}>";
        containers.Add(writer.Block($"partial {model.TypeKeyword} {model.Name}{typeParameters}"));

        BufferPairs.AppendCreateFormatterDispatch(writer);

        for (int i = containers.Count - 1; i >= 0; i--)
        {
            containers[i].Dispose();
        }
        return writer.ToStringAndReturn();
    }
}
