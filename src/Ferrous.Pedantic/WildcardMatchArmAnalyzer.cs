using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Opt-in Roslyn diagnostic analyzer (<c>FE0435</c>, inspired by <c>clippy::wildcard_enum_match_arm</c>)
/// flagging wildcard <c>_ =&gt;</c> or <c>default:</c> catch-all arms on <c>enum</c>, <c>[Closed]</c>/<c>closed</c>,
/// and <c>[DiscriminatedUnion]</c> switches so newly added variants are never silently swallowed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WildcardMatchArmAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for wildcard catch-all arms on enums, closed hierarchies, or discriminated unions.</summary>
    public const string DiagnosticId = FerrousDiagnostics.WildcardMatchArm;

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor WildcardArmRule = new(
        id: DiagnosticId,
        title: "Avoid wildcard catch-all arm on enum, closed hierarchy, or union",
        messageFormat: "wildcard catch-all arm on '{0}' will silently swallow newly added variants; help: match every variant explicitly instead of using '_' or 'default'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: false,
        helpLinkUri: HelpLinkUri);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [WildcardArmRule];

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
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? closedAttr = compilation.GetTypeByMetadataName("Ferrous.ClosedAttribute");
            INamedTypeSymbol? unionAttr = compilation.GetTypeByMetadataName("Ferrous.DiscriminatedUnionAttribute");
            INamedTypeSymbol? runtimeClosedAttr = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.IsClosedTypeAttribute");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchExpression(opContext, closedAttr, unionAttr, runtimeClosedAttr),
                OperationKind.SwitchExpression);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchStatement(opContext, closedAttr, unionAttr, runtimeClosedAttr),
                OperationKind.Switch);
        });
    }

    private static void AnalyzeSwitchExpression(
        OperationAnalysisContext context,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? unionAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchExpr = (ISwitchExpressionOperation)context.Operation;
        if (switchExpr.Value.Type is not INamedTypeSymbol targetType
            || !IsClosedMatchTarget(targetType, closedAttr, unionAttr, runtimeClosedAttr))
        {
            return;
        }

        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (arm.Guard is null && arm.Pattern is IDiscardPatternOperation)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    WildcardArmRule,
                    arm.Pattern.Syntax.GetLocation(),
                    targetType.Name));
            }
        }
    }

    private static void AnalyzeSwitchStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? unionAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchStmt = (ISwitchOperation)context.Operation;
        if (switchStmt.Value.Type is not INamedTypeSymbol targetType
            || !IsClosedMatchTarget(targetType, closedAttr, unionAttr, runtimeClosedAttr))
        {
            return;
        }

        foreach (ISwitchCaseOperation switchCase in switchStmt.Cases)
        {
            foreach (ICaseClauseOperation clause in switchCase.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation
                    || clause is IPatternCaseClauseOperation { Guard: null, Pattern: IDiscardPatternOperation })
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        WildcardArmRule,
                        clause.Syntax.GetLocation(),
                        targetType.Name));
                }
            }
        }
    }

    private static bool IsClosedMatchTarget(
        INamedTypeSymbol type,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? unionAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        return (closedAttr is not null && PedanticSymbolHelpers.HasAttribute(type, closedAttr))
            || (unionAttr is not null && PedanticSymbolHelpers.HasAttribute(type, unionAttr))
            || (runtimeClosedAttr is not null && PedanticSymbolHelpers.HasAttribute(type, runtimeClosedAttr));
    }
}
