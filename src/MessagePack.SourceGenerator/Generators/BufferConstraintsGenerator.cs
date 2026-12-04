using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace MessagePack.SourceGenerator.Generators;

public sealed record BufferConstraintModel(
    string? Namespace,
    EquatableArray<string> ContainingDeclarations,
    string TypeKeyword,
    string Name,
    EquatableArray<string> TypeParameterNames,
    EquatableArray<byte> ParameterRoles,
    string HintName)
{
    /// <summary>Set instead of an output when the shape cannot be generated; the output step reports it.</summary>
    public DiagnosticInfo? Diagnostic { get; init; }

    public static BufferConstraintModel Refused(DiagnosticInfo diagnostic) =>
        new(null, new EquatableArray<string>([]), "", "", new EquatableArray<string>([]), new EquatableArray<byte>([]), "") { Diagnostic = diagnostic };
}

/// <summary>
/// The Round's multi-targeting escape hatch for formatter authors: write
/// <c>partial class FooFormatter&lt;TWriteBuffer, TReadBuffer&gt; : IMessagePackFormatter&lt;...&gt;</c>
/// with no constraints, and this generator emits the matching partial declaration carrying <c>where T : struct,
/// IWriteBuffer/IReadBuffer</c>, plus <c>allows ref struct</c> exactly when the current compilation can express it
/// (net9.0+ runtime and C# 13+). No <c>#if</c> in user code or generated code: each TFM's compilation regenerates the
/// right shape.
///
/// Convention, not attribute: any partial type implementing IMessagePackFormatter`3 whose buffer slots are its own type
/// parameters. A single hand-written constraint on any type parameter opts the whole type out,
/// partial declarations that both carry where-clauses must match exactly (CS0265),
/// so generated and manual clauses cannot coexist. (This also means method-level buffer generics, e.g.
/// factory CreateFormatter, stay manual: C# has no way to add constraints to a method from another partial
/// declaration.)
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class BufferConstraintsGenerator : IIncrementalGenerator
{
    const byte RoleWrite = 1;
    const byte RoleRead = 2;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is TypeDeclarationSyntax { BaseList: not null } typeDeclaration &&
                    typeDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword),
                transform: static (ctx, cancellationToken) => Parse(ctx, cancellationToken))
            .Where(static model => model is not null);

        var allowsRefStruct = context.CompilationProvider.Select(static (compilation, _) => SupportsAllowsRefStruct(compilation));
        var belowFloor = LanguageGate.BelowFloor(context, models);
        // formatters whose names differ only in case would add one hint twice (see HintNames). The catch below does not
        // cover that: each output step has its own collection, and the duplicate is found when the driver joins them
        var caseTwins = HintNames.CaseTwins(models.Select(static (model, _) => model!.Diagnostic is null ? model.HintName : null));

        context.RegisterSourceOutput(models.Combine(allowsRefStruct).Combine(belowFloor).Combine(caseTwins), static (spc, twinned) =>
        {
            var (gated, twins) = twinned;
            if (gated.Right)
            {
                return;
            }
            var pair = gated.Left;
            if (pair.Left!.Diagnostic is { } refused)
            {
                spc.ReportDiagnostic(refused.ToDiagnostic());
                return;
            }
            // a thrown exception here (e.g. a duplicate hint name from colliding mid-edit declarations)
            // would discard every generated source of this generator for the pass,
            // turning one editing slip into a screenful of constraint errors, drop just the offending output instead
            try
            {
                spc.AddSource(HintNames.Distinguish(pair.Left!.HintName, twins), EmitConstraints(pair.Left!, pair.Right));
            }
            catch (ArgumentException)
            {
            }
        });
    }

    internal static bool SupportsAllowsRefStruct(Compilation compilation)
    {
        // corelib advertising ByRefLikeGenerics means the runtime executes ref-struct generic instantiations.
        // The language gate is numeric because this project pins Microsoft.CodeAnalysis 4.8,
        // whose LanguageVersion enum predates C# 13 (values are major * 100;
        // the compiler actually hosting the generator is newer and resolves Latest/Default to its own real version).
        var runtimeFeature = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeFeature");
        var runtimeSupports = runtimeFeature is not null && !runtimeFeature.GetMembers("ByRefLikeGenerics").IsEmpty;
        return runtimeSupports && compilation is CSharpCompilation csharp && (int)csharp.LanguageVersion >= 1300;
    }

    /// <summary>
    /// Whether this generator will emit the buffer constraints for <paramref name="symbol"/>: a partial declaration
    /// with a base list, and no constraint anywhere (a hand-written where-clause opts the type out). Other generators
    /// cannot see this one's output, so MessagePackGenerator asks here before judging a formatter's constraints.
    /// </summary>
    internal static bool ReceivesGeneratedConstraints(INamedTypeSymbol symbol)
    {
        if (symbol.Arity == 0 || symbol.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }
        foreach (var typeParameter in symbol.TypeParameters)
        {
            if (HasAnyConstraint(typeParameter))
            {
                return false;
            }
        }
        var partialWithBaseList = false;
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is not TypeDeclarationSyntax declaration)
            {
                return false;
            }
            if (declaration.ConstraintClauses.Count > 0)
            {
                return false;
            }
            partialWithBaseList |= declaration.BaseList is not null && declaration.Modifiers.Any(SyntaxKind.PartialKeyword);
        }
        return partialWithBaseList;
    }

    static BufferConstraintModel? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        // mid-edit code reaches this transform constantly; no shape may throw,
        // because a generator exception cancels the whole pass and every formatter in the project loses its constraints
        // at once
        try
        {
            return ParseCore(context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    static BufferConstraintModel? ParseCore(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var typeDeclaration = (TypeDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(typeDeclaration, cancellationToken) is not INamedTypeSymbol symbol ||
            symbol.Arity == 0 ||
            symbol.Name.Length == 0) // a half-typed nameless declaration would collide on hint names
        {
            return null;
        }

        // one model per type, not per partial declaration (duplicate hint names would throw at AddSource): the first
        // partial declaration that carries a base list produces the output. The syntax predicate only admits those, so
        // "first in source order" would drop a type whose leading declaration is a bare `partial class X<...> { }`.
        if (!FactoryBridgeGenerator.IsFirstDeclarationWithBaseList(symbol, typeDeclaration))
        {
            return null;
        }

        var roles = new byte[symbol.Arity];
        var found = false;
        var formatterDefinition = context.SemanticModel.Compilation.GetTypeByMetadataName("MessagePack.IMessagePackFormatter`3");
        if (formatterDefinition is not null)
        {
            foreach (var implemented in symbol.AllInterfaces)
            {
                if (!SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, formatterDefinition))
                {
                    continue;
                }
                MarkRole(implemented.TypeArguments[0], symbol, roles, RoleWrite, ref found);
                MarkRole(implemented.TypeArguments[1], symbol, roles, RoleRead, ref found);
            }
        }
        if (!found)
        {
            // Syntactic fallback: while the file is mid-edit (unresolved serialized type, incomplete base list,
            // binding poisoned by errors elsewhere) the interface may not bind semantically.
            // The constraints must survive those states, otherwise one real error explodes into a page of constraint
            // violations. Convention match by name: an IMessagePackFormatter<...> base whose first two arguments are
            // this type's own type parameters.
            MarkRolesFromBaseListSyntax(typeDeclaration, symbol, roles, ref found);
        }
        if (!found)
        {
            return null;
        }

        // Partial declarations that both carry where-clauses must carry the same ones (CS0265), so a type that constrains
        // any type parameter itself cannot receive generated constraints. One that already constrains its buffer
        // parameters wrote them by hand (a manual where-clause still being typed may not have reached the symbol yet,
        // hence the syntax-level check too): stay silent. One that constrains only its other parameters gets told what
        // to add, since the alternative is CS0453 / CS0314 on its own declaration with no hint.
        var constrainsBuffer = false;
        var constrainsOther = typeDeclaration.ConstraintClauses.Count > 0;
        for (var i = 0; i < symbol.Arity; i++)
        {
            if (HasAnyConstraint(symbol.TypeParameters[i]))
            {
                constrainsBuffer |= roles[i] != 0;
                constrainsOther |= roles[i] == 0;
            }
        }
        if (constrainsBuffer)
        {
            return null;
        }
        if (constrainsOther)
        {
            var clauses = new StringBuilder();
            for (var i = 0; i < symbol.Arity; i++)
            {
                if (roles[i] == 0)
                {
                    continue;
                }
                clauses.Append(" where ").Append(symbol.TypeParameters[i].Name).Append(" : struct");
                if ((roles[i] & RoleWrite) != 0)
                {
                    clauses.Append(", IWriteBuffer");
                }
                if ((roles[i] & RoleRead) != 0)
                {
                    clauses.Append(", IReadBuffer");
                }
            }
            return BufferConstraintModel.Refused(new DiagnosticInfo(Diagnostics.BufferConstraintsNotGenerated, $"'{symbol.ToDisplayString()}' constrains its own type parameters, so its buffer constraints cannot be generated (partial declarations that both carry where-clauses must match). Add them next to yours:{clauses}, and under NET9_0_OR_GREATER append ', allows ref struct' to each (#if).", LocationInfo.From(symbol)));
        }

        if (!ObjectParser.IsPartialChain(symbol))
        {
            // the constraints re-declare every containing type as partial too: a non-partial one would be CS0260 inside
            // the generated file, so the fix is named here instead (MsgPack010's rule for AllowPrivate types)
            return BufferConstraintModel.Refused(new DiagnosticInfo(Diagnostics.ContainingTypeNotPartial, $"'{symbol.ToDisplayString()}': every containing type must be partial for the generated buffer constraints; add the partial modifier to them.", LocationInfo.From(symbol)));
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
        hintName.Append(symbol.Name).Append('_').Append(symbol.Arity).Append(".BufferConstraints.g.cs");

        var typeParameterNames = new string[symbol.Arity];
        for (var i = 0; i < symbol.Arity; i++)
        {
            typeParameterNames[i] = ObjectParser.Identifier(symbol.TypeParameters[i].Name);
        }

        return new BufferConstraintModel(
            symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            new EquatableArray<string>([.. containingDeclarations]),
            TypeKeyword(symbol),
            ObjectParser.Identifier(symbol.Name), // a legal type name can be a keyword (`class @event`)
            new EquatableArray<string>(typeParameterNames),
            new EquatableArray<byte>(roles),
            hintName.ToString());
    }

    static void MarkRolesFromBaseListSyntax(TypeDeclarationSyntax typeDeclaration, INamedTypeSymbol symbol, byte[] roles, ref bool found)
    {
        if (typeDeclaration.BaseList is null)
        {
            return;
        }
        foreach (var baseType in typeDeclaration.BaseList.Types)
        {
            var name = baseType.Type;
            while (true)
            {
                if (name is QualifiedNameSyntax qualified)
                {
                    name = qualified.Right;
                }
                else if (name is AliasQualifiedNameSyntax aliasQualified)
                {
                    name = aliasQualified.Name;
                }
                else
                {
                    break;
                }
            }
            if (name is not GenericNameSyntax { Identifier.ValueText: "IMessagePackFormatter" } generic)
            {
                continue;
            }
            var arguments = generic.TypeArgumentList.Arguments;
            if (arguments.Count < 2)
            {
                continue;
            }
            MarkRoleByName(arguments[0], symbol, roles, RoleWrite, ref found);
            MarkRoleByName(arguments[1], symbol, roles, RoleRead, ref found);
        }
    }

    static void MarkRoleByName(TypeSyntax argument, INamedTypeSymbol owner, byte[] roles, byte role, ref bool found)
    {
        if (argument is not IdentifierNameSyntax identifier)
        {
            return;
        }
        for (var i = 0; i < owner.TypeParameters.Length; i++)
        {
            if (owner.TypeParameters[i].Name == identifier.Identifier.ValueText)
            {
                roles[i] |= role;
                found = true;
                return;
            }
        }
    }

    static void MarkRole(ITypeSymbol argument, INamedTypeSymbol owner, byte[] roles, byte role, ref bool found)
    {
        // only type parameters declared on this type can be constrained by its partial declaration;
        // parameters owned by containing types are out of reach
        if (argument is ITypeParameterSymbol typeParameter &&
            SymbolEqualityComparer.Default.Equals(typeParameter.ContainingSymbol, owner))
        {
            roles[typeParameter.Ordinal] |= role;
            found = true;
        }
    }

    internal static bool HasAnyConstraint(ITypeParameterSymbol typeParameter) =>
        typeParameter.HasValueTypeConstraint ||
        typeParameter.HasReferenceTypeConstraint ||
        typeParameter.HasConstructorConstraint ||
        typeParameter.HasNotNullConstraint ||
        typeParameter.HasUnmanagedTypeConstraint ||
        typeParameter.ConstraintTypes.Length > 0;

    static string TypeKeyword(INamedTypeSymbol type) =>
        type.IsRecord
            ? (type.TypeKind == TypeKind.Struct ? "record struct" : "record")
            : type.TypeKind switch
            {
                TypeKind.Struct => "struct",
                TypeKind.Interface => "interface",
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

    static string EmitConstraints(BufferConstraintModel model, bool allowsRefStruct)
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

        writer.Line($"partial {model.TypeKeyword} {model.Name}<{string.Join(", ", model.TypeParameterNames.AsArray())}>");
        writer.Indent();
        for (var i = 0; i < model.ParameterRoles.Length; i++)
        {
            var role = model.ParameterRoles[i];
            if (role == 0)
            {
                continue;
            }
            var constraint = $"where {model.TypeParameterNames[i]} : struct";
            if ((role & RoleWrite) != 0)
            {
                constraint += ", global::SerializerFoundation.IWriteBuffer";
            }
            if ((role & RoleRead) != 0)
            {
                constraint += ", global::SerializerFoundation.IReadBuffer";
            }
            if (allowsRefStruct)
            {
                constraint += ", allows ref struct";
            }
            writer.Line(constraint);
        }
        writer.Unindent();
        using (writer.OpenScope())
        {
        }

        for (int i = containers.Count - 1; i >= 0; i--)
        {
            containers[i].Dispose();
        }
        return writer.ToStringAndReturn();
    }
}
