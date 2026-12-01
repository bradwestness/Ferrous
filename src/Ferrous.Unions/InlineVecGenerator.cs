using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ferrous.Unions;

/// <summary>
/// Incremental Roslyn source generator for <c>[InlineVec(Capacity)]</c> producing zero-allocation,
/// <c>[InlineArray]</c>-backed fixed-capacity value-type collections (Rust's <c>arrayvec::ArrayVec</c>).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class InlineVecGenerator : IIncrementalGenerator
{
    /// <summary>Diagnostic ID reported for invalid <c>[InlineVec]</c> declarations.</summary>
    public const string InvalidInlineVecDiagnosticId = FerrousDiagnostics.InvalidInlineVec;

    private const string AttributeName = "Ferrous.InlineVecAttribute";
    private const string HelpUri = "https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions";

    private static readonly DiagnosticDescriptor InvalidVecRule = new(
        id: InvalidInlineVecDiagnosticId,
        title: "Invalid [InlineVec] declaration",
        messageFormat: "[InlineVec] struct '{0}' {1}; help: {2}",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpUri);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<VecResult> models = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeName,
                predicate: static (node, _) => node is StructDeclarationSyntax,
                transform: static (ctx, _) => ExtractModel(ctx));

        context.RegisterSourceOutput(models, static (spc, result) =>
        {
            if (result.Diagnostic is not null)
            {
                spc.ReportDiagnostic(result.Diagnostic);
                return;
            }

            if (result.Model is not null)
            {
                spc.AddSource($"{result.Model.HintName}.InlineVec.g.cs", Emit(result.Model));
            }
        });
    }

    private static VecResult ExtractModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol structSymbol || ctx.TargetNode is not StructDeclarationSyntax structDecl)
        {
            return default;
        }

        if (!structDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return Error(structDecl, structSymbol.Name, "must be declared 'partial'", $"add the 'partial' modifier to '{structSymbol.Name}'");
        }

        if (structSymbol.IsReadOnly || structSymbol.IsRefLikeType)
        {
            return Error(structDecl, structSymbol.Name, "must be a mutable non-ref 'partial struct'", $"remove 'readonly' or 'ref' from '{structSymbol.Name}'");
        }

        AttributeData? attr = ctx.Attributes.FirstOrDefault();
        if (attr is null || attr.ConstructorArguments.Length == 0 || attr.ConstructorArguments[0].Value is not int capacity || capacity <= 0)
        {
            return Error(structDecl, structSymbol.Name, "must specify a positive integer capacity", "pass a capacity greater than 0, e.g. [InlineVec(16)]");
        }

        string? elementTypeName = ResolveElementType(structSymbol, attr, out string? errorReason, out string? errorHelp);
        if (elementTypeName is null)
        {
            return Error(structDecl, structSymbol.Name, errorReason!, errorHelp!);
        }

        string ns = structSymbol.ContainingNamespace.IsGlobalNamespace ? string.Empty : structSymbol.ContainingNamespace.ToDisplayString();
        string accessibility = structSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        string typeParamSuffix = structSymbol.TypeParameters.Length == 1 ? $"<{structSymbol.TypeParameters[0].Name}>" : string.Empty;
        string hintBase = structSymbol.TypeParameters.Length == 1 ? $"{structSymbol.Name}_{structSymbol.TypeParameters[0].Name}" : structSymbol.Name;
        string hintName = string.IsNullOrEmpty(ns) ? hintBase : $"{ns}.{hintBase}";

        return VecResult.Success(new VecModel(ns, accessibility, structSymbol.Name, typeParamSuffix, elementTypeName, capacity, hintName));
    }

    private static string? ResolveElementType(INamedTypeSymbol structSymbol, AttributeData attr, out string? reason, out string? help)
    {
        ITypeSymbol? explicitElement = attr.ConstructorArguments.Length >= 2
            ? attr.ConstructorArguments[1].Value as ITypeSymbol
            : null;

        if (structSymbol.TypeParameters.Length == 1 && explicitElement is null)
        {
            reason = null;
            help = null;
            return structSymbol.TypeParameters[0].Name;
        }

        if (structSymbol.TypeParameters.Length == 0 && explicitElement is not null)
        {
            reason = null;
            help = null;
            return explicitElement.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        if (structSymbol.TypeParameters.Length == 0)
        {
            reason = "is non-generic and missing an explicit element type";
            help = $"pass typeof(TElement) to [InlineVec(N, typeof(int))] or make '{structSymbol.Name}' generic with one type parameter";
            return null;
        }

        reason = "must have either one generic type parameter (with [InlineVec(N)]) or zero type parameters (with [InlineVec(N, typeof(T))])";
        help = $"declare either '[InlineVec(N)] partial struct {structSymbol.Name}<T>' or '[InlineVec(N, typeof(int))] partial struct {structSymbol.Name}'";
        return null;
    }

    private static VecResult Error(StructDeclarationSyntax decl, string name, string reason, string help)
    {
        return VecResult.Error(Diagnostic.Create(InvalidVecRule, decl.Identifier.GetLocation(), name, reason, help));
    }

    private static string Emit(VecModel model)
    {
        string cap = model.Capacity.ToString(CultureInfo.InvariantCulture);
        string t = model.ElementType;
        var sb = new StringBuilder();

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" partial struct ").Append(model.StructName).AppendLine(model.TypeParamSuffix);
        sb.AppendLine("{");
        sb.Append("    [global::System.Runtime.CompilerServices.InlineArray(").Append(cap).AppendLine(")]");
        sb.AppendLine("    private struct Storage");
        sb.AppendLine("    {");
        sb.Append("        private ").Append(t).AppendLine(" _element0;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private Storage _storage;");
        sb.AppendLine("    private int _count;");
        sb.AppendLine();
        sb.Append("    /// <summary>Gets the compile-time fixed capacity (").Append(cap).AppendLine(").</summary>");
        sb.Append("    public const int MaxCapacity = ").Append(cap).AppendLine(";");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets the number of elements currently stored.</summary>");
        sb.AppendLine("    public readonly int Count => _count;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets the fixed capacity of this inline vector.</summary>");
        sb.AppendLine("    public readonly int Capacity => MaxCapacity;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets the number of free slots remaining before reaching capacity.</summary>");
        sb.AppendLine("    public readonly int RemainingCapacity => MaxCapacity - _count;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets a value indicating whether the vector contains zero elements.</summary>");
        sb.AppendLine("    public readonly bool IsEmpty => _count == 0;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets a value indicating whether the vector has reached <see cref=\"MaxCapacity\"/>.</summary>");
        sb.AppendLine("    public readonly bool IsFull => _count == MaxCapacity;");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Returns a writable <see cref=\"global::System.Span{T}\"/> over the written elements.</summary>");
        sb.AppendLine("    [global::System.Diagnostics.CodeAnalysis.UnscopedRef]");
        sb.Append("    public global::System.Span<").Append(t).Append("> AsSpan() => ((global::System.Span<").Append(t).AppendLine(">)_storage)[.._count];");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Returns a <see cref=\"global::System.ReadOnlySpan{T}\"/> over the written elements.</summary>");
        sb.AppendLine("    [global::System.Diagnostics.CodeAnalysis.UnscopedRef]");
        sb.Append("    public global::System.ReadOnlySpan<").Append(t).Append("> AsReadOnlySpan() => ((global::System.ReadOnlySpan<").Append(t).AppendLine(">)_storage)[.._count];");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Gets a reference to the written element at <paramref name=\"index\"/>.</summary>");
        sb.AppendLine("    [global::System.Diagnostics.CodeAnalysis.UnscopedRef]");
        sb.Append("    public ref ").Append(t).AppendLine(" this[int index] => ref AsSpan()[index];");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Attempts to append <paramref name=\"item\"/> without allocating.</summary>");
        sb.Append("    public bool TryPush(").Append(t).AppendLine(" item)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (_count >= MaxCapacity)");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        _storage[_count] = item;");
        sb.AppendLine("        _count++;");
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Attempts to append all elements from <paramref name=\"items\"/> atomically.</summary>");
        sb.Append("    public bool TryPushRange(scoped global::System.ReadOnlySpan<").Append(t).AppendLine("> items)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (items.Length > MaxCapacity - _count)");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.Append("        items.CopyTo(((global::System.Span<").Append(t).AppendLine(">)_storage)[_count..]);");
        sb.AppendLine("        _count += items.Length;");
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Removes and returns the last element, or <see langword=\"false\"/> if empty.</summary>");
        sb.Append("    public bool TryPop([global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out ").Append(t).AppendLine(" item)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (_count == 0)");
        sb.AppendLine("        {");
        sb.AppendLine("            item = default;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        _count--;");
        sb.AppendLine("        item = _storage[_count];");
        sb.Append("        if (global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<").Append(t).AppendLine(">())");
        sb.AppendLine("        {");
        sb.AppendLine("            _storage[_count] = default!;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Clears all elements from the vector.</summary>");
        sb.AppendLine("    public void Clear()");
        sb.AppendLine("    {");
        sb.Append("        if (_count > 0 && global::System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<").Append(t).AppendLine(">())");
        sb.AppendLine("        {");
        sb.AppendLine("            AsSpan().Clear();");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        _count = 0;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>Copies the written elements into a newly allocated exact-sized array.</summary>");
        sb.Append("    public ").Append(t).AppendLine("[] ToArray() => _count == 0 ? [] : AsReadOnlySpan().ToArray();");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private readonly struct VecResult(VecModel? model, Diagnostic? diagnostic)
    {
        public VecModel? Model { get; } = model;

        public Diagnostic? Diagnostic { get; } = diagnostic;

        public static VecResult Success(VecModel model) => new(model, null);

        public static VecResult Error(Diagnostic diagnostic) => new(null, diagnostic);
    }

    private sealed class VecModel(
        string ns,
        string accessibility,
        string structName,
        string typeParamSuffix,
        string elementType,
        int capacity,
        string hintName)
    {
        public string Namespace { get; } = ns;

        public string Accessibility { get; } = accessibility;

        public string StructName { get; } = structName;

        public string TypeParamSuffix { get; } = typeParamSuffix;

        public string ElementType { get; } = elementType;

        public int Capacity { get; } = capacity;

        public string HintName { get; } = hintName;
    }
}
