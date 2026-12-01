using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0444</c>) flagging culture-dependent <c>Parse</c>,
/// <c>TryParse</c>, and <c>ToString</c> calls on numeric and date/time types that omit
/// an explicit <c>IFormatProvider</c> (such as <c>CultureInfo.InvariantCulture</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CultureInvarianceAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for culture-dependent numeric/date formatting or parsing.</summary>
    public const string DiagnosticId = FerrousDiagnostics.CultureDependentFormatting;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly HashSet<string> CultureSensitiveMetadataNames =
    [
        "Byte", "SByte",
        "Int16", "UInt16",
        "Int32", "UInt32",
        "Int64", "UInt64",
        "IntPtr", "UIntPtr",
        "Single", "Double", "Decimal",
        "Half", "Int128", "UInt128",
        "DateTime", "DateTimeOffset",
        "DateOnly", "TimeOnly", "TimeSpan",
    ];

    private static readonly DiagnosticDescriptor CultureRule = new(
        id: DiagnosticId,
        title: "Culture-dependent Parse/TryParse/ToString without IFormatProvider",
        messageFormat: "'{0}.{1}()' depends on the current thread culture; help: pass 'CultureInfo.InvariantCulture' (or an explicit 'IFormatProvider') for deterministic behavior",
        category: "Globalization",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CultureRule];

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
            INamedTypeSymbol? formatProvider = compilationContext.Compilation.GetTypeByMetadataName("System.IFormatProvider");
            if (formatProvider is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, formatProvider),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol formatProvider)
    {
        var inv = (IInvocationOperation)context.Operation;
        IMethodSymbol method = inv.TargetMethod;
        if (method.Name is not ("Parse" or "TryParse" or "ToString"))
        {
            return;
        }

        INamedTypeSymbol? containing = method.ContainingType;
        if (containing is null
            || containing.ContainingNamespace?.ToDisplayString() != "System"
            || !CultureSensitiveMetadataNames.Contains(containing.MetadataName))
        {
            return;
        }

        foreach (IParameterSymbol param in method.Parameters)
        {
            if (SymbolEqualityComparer.Default.Equals(param.Type, formatProvider))
            {
                return;
            }
        }

        context.ReportDiagnostic(Diagnostic.Create(
            CultureRule,
            inv.Syntax.GetLocation(),
            containing.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            method.Name));
    }
}
