using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Roslyn diagnostic analyzer (<c>FE0445</c>) enforcing typed, testable time discipline
/// by flagging ambient wall-clock reads (<c>DateTime.Now</c>, <c>DateTime.Today</c>,
/// <c>DateTime.UtcNow</c>, <c>DateTimeOffset.Now</c>, <c>DateTimeOffset.UtcNow</c>)
/// in favor of injected <c>TimeProvider</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TimeDisciplineAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for ambient wall-clock time access.</summary>
    public const string DiagnosticId = FerrousDiagnostics.AmbientClockAccess;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor TimeDisciplineRule = new(
        id: DiagnosticId,
        title: "Avoid ambient wall-clock time access; inject TimeProvider",
        messageFormat: "ambient clock access '{0}' {1}; help: {2}",
        category: "Design",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [TimeDisciplineRule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzePropertyReference, OperationKind.PropertyReference);
    }

    private static void AnalyzePropertyReference(OperationAnalysisContext context)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        IPropertySymbol prop = propRef.Property;
        if (!prop.IsStatic)
        {
            return;
        }

        string? typeName = prop.ContainingType?.ToDisplayString();
        if (typeName == "System.DateTime" && prop.Name is "Now" or "Today")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                TimeDisciplineRule,
                propRef.Syntax.GetLocation(),
                $"DateTime.{prop.Name}",
                "is timezone-dependent and untestable",
                "inject 'TimeProvider' and call 'timeProvider.GetUtcNow()' (or use 'DateTimeOffset.UtcNow' at the composition root)"));
            return;
        }

        if (typeName == "System.DateTimeOffset" && prop.Name == "Now")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                TimeDisciplineRule,
                propRef.Syntax.GetLocation(),
                "DateTimeOffset.Now",
                "depends on the host machine's local timezone and is untestable",
                "inject 'TimeProvider' and call 'timeProvider.GetUtcNow()'"));
            return;
        }

        if (typeName is "System.DateTime" or "System.DateTimeOffset" && prop.Name == "UtcNow")
        {
            string shortType = typeName == "System.DateTime" ? "DateTime" : "DateTimeOffset";
            string help = IsMonotonicDeadlinePattern(propRef)
                ? "use 'Stopwatch.GetTimestamp()' or 'TimeProvider.GetTimestamp()' for monotonic polling deadlines"
                : "inject 'TimeProvider' and call 'timeProvider.GetUtcNow()'";

            context.ReportDiagnostic(Diagnostic.Create(
                TimeDisciplineRule,
                propRef.Syntax.GetLocation(),
                $"{shortType}.UtcNow",
                "reads the ambient system clock directly, making time-dependent logic non-deterministic in tests",
                help));
        }
    }

    private static bool IsMonotonicDeadlinePattern(IPropertyReferenceOperation propRef)
    {
        // Pattern 1: DateTime.UtcNow.AddSeconds(...) / AddMilliseconds(...) / Add(...)
        if (propRef.Parent is IInvocationOperation inv
            && inv.Instance == propRef
            && inv.TargetMethod.Name.StartsWith("Add", StringComparison.Ordinal))
        {
            return true;
        }

        // Pattern 2: DateTime.UtcNow < deadline (or <=, >, >=)
        if (propRef.Parent is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.LessThan
                    or BinaryOperatorKind.LessThanOrEqual
                    or BinaryOperatorKind.GreaterThan
                    or BinaryOperatorKind.GreaterThanOrEqual,
            })
        {
            return true;
        }

        return false;
    }
}
