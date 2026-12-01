using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0441</c>) flagging by-value parameters of C# 12+
/// <c>[InlineArray(N)]</c> structs (where <c>N &gt;= 4</c>), which copy the entire inline
/// buffer on the stack and silently discard any mutations made by the callee.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InlineArraySafetyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for passing an <c>[InlineArray]</c> struct by value.</summary>
    public const string DiagnosticId = FerrousDiagnostics.InlineArrayPassedByValue;

    private const int MinInlineArrayLength = 4;
    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor InlineArrayByValueRule = new(
        id: DiagnosticId,
        title: "Avoid passing [InlineArray] struct by value",
        messageFormat: "parameter '{0}' of [InlineArray({1})] struct '{2}' is passed by value, copying the entire inline buffer; help: pass by 'ref', 'in', or 'Span<T>' / 'ReadOnlySpan<T>' instead",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [InlineArrayByValueRule];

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
            INamedTypeSymbol? inlineArrayAttr = compilationContext.Compilation
                .GetTypeByMetadataName("System.Runtime.CompilerServices.InlineArrayAttribute");
            if (inlineArrayAttr is null)
            {
                return;
            }

            compilationContext.RegisterSymbolAction(
                symContext => AnalyzeMethod(symContext, inlineArrayAttr),
                SymbolKind.Method);
        });
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context, INamedTypeSymbol inlineArrayAttr)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.IsImplicitlyDeclared)
        {
            return;
        }

        foreach (IParameterSymbol param in method.Parameters)
        {
            if (param.RefKind != RefKind.None)
            {
                continue;
            }

            if (param.Type is INamedTypeSymbol { TypeKind: TypeKind.Struct } structType
                && TryGetInlineArrayLength(structType, inlineArrayAttr, out int length)
                && length >= MinInlineArrayLength)
            {
                Location loc = param.Locations.Length > 0 ? param.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(
                    InlineArrayByValueRule,
                    loc,
                    param.Name,
                    length,
                    structType.Name));
            }
        }
    }

    private static bool TryGetInlineArrayLength(
        INamedTypeSymbol type,
        INamedTypeSymbol inlineArrayAttr,
        out int length)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, inlineArrayAttr)
                && attr.ConstructorArguments.Length == 1
                && attr.ConstructorArguments[0].Value is int n)
            {
                length = n;
                return true;
            }
        }

        length = 0;
        return false;
    }
}
