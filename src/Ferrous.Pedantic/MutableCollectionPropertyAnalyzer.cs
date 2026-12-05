using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn analyzer (<c>FE0428</c>) flagging mutable collection properties (<c>List&lt;T&gt;</c>,
/// <c>Dictionary&lt;K, V&gt;</c>, <c>HashSet&lt;T&gt;</c>, <c>T[]</c>, etc.) exposed on
/// <c>record</c> types or <c>[Immutable]</c>-annotated types.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MutableCollectionPropertyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for mutable collection properties on immutable/record DTOs.</summary>
    public const string DiagnosticId = FerrousDiagnostics.MutableCollectionProperty;

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Avoid mutable collection properties on record or [Immutable] types",
        messageFormat: "property '{0}' on '{1}' exposes mutable collection type '{2}'; help: use 'ImmutableArray<T>', 'ImmutableDictionary<K, V>', or 'IReadOnlyList<T>' (note: interface enumeration may box on hot paths) to preserve value immutability",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers");

    private static readonly HashSet<string> MutableGenericCollectionMetadataNames = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.LinkedList`1",
        "System.Collections.Generic.SortedList`2",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedSet`1",
        "System.Collections.Generic.IList`1",
        "System.Collections.Generic.ICollection`1",
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.ISet`1",
        "System.Collections.ObjectModel.Collection`1",
        "System.Collections.ObjectModel.ObservableCollection`1",
    };

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(AnalyzeProperty, SymbolKind.Property);
    }

    private static void AnalyzeProperty(SymbolAnalysisContext context)
    {
        if (context.Symbol is not IPropertySymbol prop || prop.IsStatic || prop.IsImplicitlyDeclared)
        {
            return;
        }

        if (prop.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
        {
            return;
        }

        INamedTypeSymbol? containingType = prop.ContainingType;
        if (containingType is null || (!containingType.IsRecord && !HasImmutableAttribute(containingType)))
        {
            return;
        }

        if (!IsTypeChainAccessible(containingType))
        {
            return;
        }

        bool includeByteArrays = ShouldIncludeByteArrays(context, prop);
        if (!IsMutableCollectionType(prop.Type, includeByteArrays))
        {
            return;
        }

        Location location = prop.Locations.FirstOrDefault() ?? Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            Rule,
            location,
            prop.Name,
            containingType.Name,
            prop.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static bool IsTypeChainAccessible(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal || cur.DeclaredAccessibility is Accessibility.Private or Accessibility.NotApplicable)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ShouldIncludeByteArrays(SymbolAnalysisContext context, IPropertySymbol prop)
    {
        SyntaxTree? tree = prop.Locations.FirstOrDefault()?.SourceTree;
        if (tree is not null)
        {
            AnalyzerConfigOptions treeOptions = context.Options.AnalyzerConfigOptionsProvider.GetOptions(tree);
            if (treeOptions.TryGetValue("dotnet_diagnostic.FE0428.include_byte_arrays", out string? value))
            {
                return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        return context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
                "dotnet_diagnostic.FE0428.include_byte_arrays",
                out string? globalValue)
            && string.Equals(globalValue, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasImmutableAttribute(INamedTypeSymbol type)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            string? name = attr.AttributeClass?.ToDisplayString();
            if (name is "Ferrous.ImmutableAttribute" or "ImmutableAttribute")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutableCollectionType(ITypeSymbol type, bool includeByteArrays)
    {
        if (type is IArrayTypeSymbol arrayType)
        {
            if (!includeByteArrays
                && arrayType.ElementType.SpecialType is SpecialType.System_Byte or SpecialType.System_Char)
            {
                return false;
            }

            return true;
        }

        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            string metadataName = $"{named.ContainingNamespace.ToDisplayString()}.{named.MetadataName}";
            return MutableGenericCollectionMetadataNames.Contains(metadataName);
        }

        return false;
    }
}
