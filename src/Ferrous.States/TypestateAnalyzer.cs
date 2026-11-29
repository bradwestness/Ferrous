using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.States;

/// <summary>
/// Roslyn diagnostic analyzer that enforces linear typestate protocols declared with
/// <c>[Typestate]</c> and <c>[ConsumesSelf]</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TypestateAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID reported when a non-initial <c>[Typestate]</c> type is constructed outside a state transition.
    /// </summary>
    public const string DirectConstructionDiagnosticId = "FE0300";

    /// <summary>
    /// Diagnostic ID reported when a transition method between <c>[Typestate]</c> types omits <c>[ConsumesSelf]</c>.
    /// </summary>
    public const string MissingConsumesSelfDiagnosticId = "FE0301";

    /// <summary>
    /// Diagnostic ID reported when the resulting state of a <c>[ConsumesSelf]</c> transition is discarded.
    /// </summary>
    public const string DiscardedTransitionDiagnosticId = "FE0302";

    private const string TypestateAttributeName = "Ferrous.TypestateAttribute";
    private const string ConsumesSelfAttributeName = "Ferrous.ConsumesSelfAttribute";

    private static readonly DiagnosticDescriptor DirectConstructionRule = new(
        id: DirectConstructionDiagnosticId,
        title: "Non-initial typestate cannot be constructed directly",
        messageFormat: "Typestate '{0}' is not an initial state and may only be constructed inside a [ConsumesSelf] transition method",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Mark entry states with [Typestate(IsInitial = true)]. Non-initial states must be produced by [ConsumesSelf] transition methods to preserve protocol ordering.");

    private static readonly DiagnosticDescriptor MissingConsumesSelfRule = new(
        id: MissingConsumesSelfDiagnosticId,
        title: "Typestate transition should be annotated with [ConsumesSelf]",
        messageFormat: "Method '{0}' transitions from typestate '{1}' to '{2}' without [ConsumesSelf]",
        category: "Design",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Annotate typestate transition methods with [ConsumesSelf] so Ferrous.Ownership prevents callers from reusing the stale state instance.");

    private static readonly DiagnosticDescriptor DiscardedTransitionRule = new(
        id: DiscardedTransitionDiagnosticId,
        title: "Typestate transition result must be captured",
        messageFormat: "Resulting typestate '{0}' from transition '{1}' was discarded",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Capture the new state returned by a [ConsumesSelf] transition method, or explicitly discard it with '_ = ...'.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DirectConstructionRule, MissingConsumesSelfRule, DiscardedTransitionRule];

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
            INamedTypeSymbol? typestateAttr = compilationContext.Compilation.GetTypeByMetadataName(TypestateAttributeName);
            INamedTypeSymbol? consumesSelfAttr = compilationContext.Compilation.GetTypeByMetadataName(ConsumesSelfAttributeName);

            if (typestateAttr is null || consumesSelfAttr is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeObjectCreation(opContext, typestateAttr, consumesSelfAttr),
                OperationKind.ObjectCreation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeExpressionStatement(opContext, typestateAttr, consumesSelfAttr),
                OperationKind.ExpressionStatement);

            compilationContext.RegisterSymbolAction(
                symbolContext => AnalyzeMethod(symbolContext, typestateAttr, consumesSelfAttr),
                SymbolKind.Method);
        });
    }

    private static void AnalyzeObjectCreation(
        OperationAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (creation.Type is null || !TryGetTypestateInfo(creation.Type, typestateAttr, out bool isInitial) || isInitial)
        {
            return;
        }

        ISymbol containingSymbol = context.ContainingSymbol;

        // Allowed inside the target typestate type itself or inside a [ConsumesSelf] transition method
        if (SymbolEqualityComparer.Default.Equals(containingSymbol.ContainingType, creation.Type))
        {
            return;
        }

        if (containingSymbol is IMethodSymbol method && HasAttribute(method, consumesSelfAttr))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DirectConstructionRule,
            creation.Syntax.GetLocation(),
            creation.Type.Name));
    }

    private static void AnalyzeMethod(
        SymbolAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (method.IsStatic || method.MethodKind != MethodKind.Ordinary)
        {
            return;
        }

        INamedTypeSymbol? containingType = method.ContainingType;
        if (containingType is null || !TryGetTypestateInfo(containingType, typestateAttr, out _))
        {
            return;
        }

        if (!TryGetTypestateInfo(method.ReturnType, typestateAttr, out _))
        {
            return;
        }

        if (SymbolEqualityComparer.Default.Equals(containingType, method.ReturnType))
        {
            return;
        }

        if (HasAttribute(method, consumesSelfAttr))
        {
            return;
        }

        Location location = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            MissingConsumesSelfRule,
            location,
            method.Name,
            containingType.Name,
            method.ReturnType.Name));
    }

    private static void AnalyzeExpressionStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol typestateAttr,
        INamedTypeSymbol consumesSelfAttr)
    {
        var statement = (IExpressionStatementOperation)context.Operation;
        IOperation expr = statement.Operation;
        while (expr is IConversionOperation conv)
        {
            expr = conv.Operand;
        }

        if (expr is not IInvocationOperation invocation)
        {
            return;
        }

        if (!HasAttribute(invocation.TargetMethod, consumesSelfAttr))
        {
            return;
        }

        if (!TryGetTypestateInfo(invocation.TargetMethod.ReturnType, typestateAttr, out _))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiscardedTransitionRule,
            statement.Syntax.GetLocation(),
            invocation.TargetMethod.ReturnType.Name,
            invocation.TargetMethod.Name));
    }

    private static bool TryGetTypestateInfo(ISymbol symbol, INamedTypeSymbol typestateAttr, out bool isInitial)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, typestateAttr))
            {
                isInitial = false;
                foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
                {
                    if (namedArg.Key == "IsInitial" && namedArg.Value.Value is bool flag)
                    {
                        isInitial = flag;
                    }
                }

                return true;
            }
        }

        isInitial = false;
        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }
}
