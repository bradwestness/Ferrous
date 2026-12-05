using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer enforcing Rust-grade hashing and equality invariants:
/// <list type="bullet">
///   <item><description><c>FE0433</c>: Mutable field or property referenced in <c>GetHashCode()</c> (<c>clippy::mutable_key_type</c>).</description></item>
///   <item><description><c>FE0437</c>: <c>struct</c> used as a hash collection key without implementing <c>IEquatable&lt;T&gt;</c> (boxing + reflection fallback).</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EqualityAndHashAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for reading mutable fields/properties inside <c>GetHashCode()</c>.</summary>
    public const string MutableHashKeyDiagnosticId = FerrousDiagnostics.MutableHashCodeKey;

    /// <summary>Diagnostic ID for using a <c>struct</c> without <c>IEquatable&lt;T&gt;</c> as a hash collection key.</summary>
    public const string StructHashBoxingDiagnosticId = FerrousDiagnostics.NonEquatableStructHashKey;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor MutableHashKeyRule = new(
        id: MutableHashKeyDiagnosticId,
        title: "Mutable member used in GetHashCode()",
        messageFormat: "GetHashCode() on '{0}' reads mutable member '{1}', which can corrupt Dictionary/HashSet lookups if mutated; help: make '{1}' 'readonly' or 'init'-only",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor StructHashBoxingRule = new(
        id: StructHashBoxingDiagnosticId,
        title: "Struct hash key does not implement IEquatable<T>",
        messageFormat: "struct '{0}' used as key in '{1}' does not implement 'IEquatable<{0}>' and will box on lookups; help: implement 'IEquatable<{0}>' or convert '{0}' to a 'readonly record struct'",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> HashCollectionMetadataNames =
    [
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Concurrent.ConcurrentDictionary`2",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableHashSet`1",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
        MutableHashKeyRule,
        StructHashBoxingRule,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            INamedTypeSymbol? iEquatable = compilationContext.Compilation.GetTypeByMetadataName("System.IEquatable`1");

            compilationContext.RegisterOperationBlockAction(AnalyzeGetHashCodeBlock);
            if (iEquatable is not null)
            {
                compilationContext.RegisterOperationAction(
                    opContext => AnalyzeHashCollectionCreation(opContext, iEquatable),
                    OperationKind.ObjectCreation);
            }
        });
    }

    private static void AnalyzeGetHashCodeBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol { Name: "GetHashCode", Parameters.Length: 0, IsStatic: false } method)
        {
            return;
        }

        INamedTypeSymbol? containingType = method.ContainingType;
        if (containingType is null || containingType.IsReadOnly)
        {
            return;
        }

        var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (IOperation block in context.OperationBlocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (op is IFieldReferenceOperation { Field: { IsStatic: false, IsReadOnly: false, IsConst: false } field }
                    && SymbolEqualityComparer.Default.Equals(field.ContainingType, containingType)
                    && reported.Add(field))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        MutableHashKeyRule,
                        op.Syntax.GetLocation(),
                        containingType.Name,
                        field.Name));
                }
                else if (op is IPropertyReferenceOperation { Property: { IsStatic: false, SetMethod: { IsInitOnly: false } } prop }
                    && SymbolEqualityComparer.Default.Equals(prop.ContainingType, containingType)
                    && reported.Add(prop))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        MutableHashKeyRule,
                        op.Syntax.GetLocation(),
                        containingType.Name,
                        prop.Name));
                }
            }
        }
    }

    private static void AnalyzeHashCollectionCreation(OperationAnalysisContext context, INamedTypeSymbol iEquatable)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (creation.Type is not INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: >= 1 } colType)
        {
            return;
        }

        string metadataName = $"{colType.ContainingNamespace.ToDisplayString()}.{colType.OriginalDefinition.MetadataName}";
        if (!HashCollectionMetadataNames.Contains(metadataName))
        {
            return;
        }

        // Skip if an explicit IEqualityComparer<TKey> argument was provided.
        if (creation.Arguments.Any(static a => a.Parameter?.Type is INamedTypeSymbol p
            && p.OriginalDefinition.MetadataName == "IEqualityComparer`1"))
        {
            return;
        }

        ITypeSymbol keyType = UnwrapNullable(colType.TypeArguments[0]);
        if (keyType is not INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } structKey)
        {
            return;
        }

        if (structKey.IsTupleType)
        {
            INamedTypeSymbol? nonEquatableElement = FindNonEquatableTupleElement(structKey, iEquatable);
            if (nonEquatableElement is null)
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                StructHashBoxingRule,
                creation.Syntax.GetLocation(),
                nonEquatableElement.Name,
                colType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            return;
        }

        if (ImplementsEquatable(structKey, iEquatable))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            StructHashBoxingRule,
            creation.Syntax.GetLocation(),
            structKey.Name,
            colType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static ITypeSymbol UnwrapNullable(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
        {
            return nullable.TypeArguments[0];
        }

        return type;
    }

    private static INamedTypeSymbol? FindNonEquatableTupleElement(INamedTypeSymbol tupleType, INamedTypeSymbol iEquatable)
    {
        foreach (IFieldSymbol element in tupleType.TupleElements)
        {
            ITypeSymbol unwrapped = UnwrapNullable(element.Type);
            if (unwrapped is not INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } structElem)
            {
                continue;
            }

            if (structElem.IsTupleType)
            {
                INamedTypeSymbol? nested = FindNonEquatableTupleElement(structElem, iEquatable);
                if (nested is not null)
                {
                    return nested;
                }
            }
            else if (!ImplementsEquatable(structElem, iEquatable))
            {
                return structElem;
            }
        }

        return null;
    }

    private static bool ImplementsEquatable(INamedTypeSymbol structType, INamedTypeSymbol iEquatable)
    {
        INamedTypeSymbol effectiveType = structType.TupleUnderlyingType ?? structType;
        foreach (INamedTypeSymbol iface in effectiveType.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, iEquatable)
                && iface.TypeArguments.Length == 1
                && SymbolEqualityComparer.Default.Equals(iface.TypeArguments[0], effectiveType))
            {
                return true;
            }
        }

        return false;
    }
}
