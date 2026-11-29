using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Clippy-style pedantic Roslyn diagnostic analyzer enforcing Rust-inspired safety and zero-allocation lints
/// (<c>FE0400</c>–<c>FE0404</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PedanticAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Diagnostic ID for non-exhaustive <c>enum</c> <c>switch</c> expressions/statements.</summary>
    public const string ExhaustiveEnumDiagnosticId = "FE0400";

    /// <summary>Diagnostic ID for calling <c>Unwrap</c>/<c>Expect</c> on <c>Result</c> or <c>Option</c>.</summary>
    public const string UnwrapUsedDiagnosticId = "FE0401";

    /// <summary>Diagnostic ID for throwing exceptions inside <c>[NoThrow]</c> or <c>Result</c>-returning methods.</summary>
    public const string ThrowInResultOrNoThrowDiagnosticId = "FE0402";

    /// <summary>Diagnostic ID for capturing lambdas passed to <c>ScopeGuard.Defer(Action)</c>.</summary>
    public const string CapturingScopeGuardClosureDiagnosticId = "FE0403";

    /// <summary>Diagnostic ID for default-initializing <c>Result&lt;T, TError&gt;</c> or <c>[DiscriminatedUnion]</c> structs.</summary>
    public const string UninitializedDefaultDiagnosticId = "FE0404";

    private const string HelpLinkUri = "https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers";

    private static readonly DiagnosticDescriptor ExhaustiveEnumRule = new(
        id: ExhaustiveEnumDiagnosticId,
        title: "Non-exhaustive switch on enum",
        messageFormat: "non-exhaustive switch on enum '{0}': missing member(s) {1}; help: handle every enum member explicitly",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Switch expressions and statements on enum values should handle all declared enum members.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnwrapUsedRule = new(
        id: UnwrapUsedDiagnosticId,
        title: "Avoid Unwrap/Expect in production code",
        messageFormat: "calling '{0}()' on '{1}' may throw at runtime; help: handle both cases safely with 'Match(...)', 'TryGet*(...)', or 'UnwrapOr(...)'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Equivalent to clippy::unwrap_used and clippy::expect_used. Prefer total combinators over throwing unwraps.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor ThrowInResultOrNoThrowRule = new(
        id: ThrowInResultOrNoThrowDiagnosticId,
        title: "Avoid throwing inside Result-returning or [NoThrow] methods",
        messageFormat: "throwing an exception inside '{0}' breaks explicit error handling; help: return 'Result.Err(...)' or handle the failure without throwing",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Equivalent to clippy::panic_in_result_fn. Methods returning Result<T, TError> or annotated with [NoThrow] should not throw exceptions.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor CapturingScopeGuardClosureRule = new(
        id: CapturingScopeGuardClosureDiagnosticId,
        title: "Avoid capturing closures in ScopeGuard.Defer",
        messageFormat: "lambda passed to 'ScopeGuard.Defer(...)' captures {0} and allocates on the heap; help: use the zero-allocation overload 'ScopeGuard.Defer(state, static s => ...)'",
        category: "Performance",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Capturing lambdas allocate a closure object on the heap, defeating ScopeGuard's zero-allocation guarantee.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UninitializedDefaultRule = new(
        id: UninitializedDefaultDiagnosticId,
        title: "Uninitialized Result or discriminated union default",
        messageFormat: "default-initialized '{0}' is invalid and will throw at runtime; help: construct it via a static factory method such as 'Result.Ok(...)' or a union variant",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Result<T, TError> and [DiscriminatedUnion] structs use 0 as an uninitialized sentinel state and must be constructed via factory methods.",
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> UnwrapMethodNames = ["Unwrap", "UnwrapErr", "Expect", "ExpectErr"];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [ExhaustiveEnumRule, UnwrapUsedRule, ThrowInResultOrNoThrowRule, CapturingScopeGuardClosureRule, UninitializedDefaultRule];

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
            INamedTypeSymbol? exhaustiveAttr = compilation.GetTypeByMetadataName("Ferrous.ExhaustiveAttribute");
            INamedTypeSymbol? noThrowAttr = compilation.GetTypeByMetadataName("Ferrous.NoThrowAttribute");
            INamedTypeSymbol? unionAttr = compilation.GetTypeByMetadataName("Ferrous.DiscriminatedUnionAttribute");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");
            INamedTypeSymbol? optionType = compilation.GetTypeByMetadataName("Ferrous.Results.Option`1");
            INamedTypeSymbol? scopeGuardType = compilation.GetTypeByMetadataName("Ferrous.Guard.ScopeGuard");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchExpression(opContext, exhaustiveAttr),
                OperationKind.SwitchExpression);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchStatement(opContext, exhaustiveAttr),
                OperationKind.Switch);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, resultType, optionType, scopeGuardType),
                OperationKind.Invocation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeThrow(opContext, noThrowAttr, resultType),
                OperationKind.Throw);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeDefaultOrCreation(opContext, resultType, unionAttr),
                OperationKind.DefaultValue,
                OperationKind.ObjectCreation);
        });
    }

    private static void AnalyzeSwitchExpression(OperationAnalysisContext context, INamedTypeSymbol? exhaustiveAttr)
    {
        var switchExpr = (ISwitchExpressionOperation)context.Operation;
        if (switchExpr.Value.Type is not INamedTypeSymbol enumType || enumType.TypeKind != TypeKind.Enum)
        {
            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(enumType, exhaustiveAttr);
        var covered = new HashSet<object>();
        bool hasCatchAll = false;

        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (arm.Guard is not null)
            {
                continue;
            }

            if (arm.Pattern is IDiscardPatternOperation or IDeclarationPatternOperation { MatchesNull: true })
            {
                hasCatchAll = true;
                continue;
            }

            CollectEnumValues(arm.Pattern, covered);
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingEnumMembers(context, enumType, covered, switchExpr.Syntax.GetLocation());
    }

    private static void AnalyzeSwitchStatement(OperationAnalysisContext context, INamedTypeSymbol? exhaustiveAttr)
    {
        var switchStmt = (ISwitchOperation)context.Operation;
        if (switchStmt.Value.Type is not INamedTypeSymbol enumType || enumType.TypeKind != TypeKind.Enum)
        {
            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(enumType, exhaustiveAttr);
        var covered = new HashSet<object>();
        bool hasCatchAll = false;

        foreach (ISwitchCaseOperation switchCase in switchStmt.Cases)
        {
            foreach (ICaseClauseOperation clause in switchCase.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    hasCatchAll = true;
                    continue;
                }

                if (clause is ISingleValueCaseClauseOperation single && single.Value.ConstantValue is { HasValue: true, Value: not null })
                {
                    covered.Add(single.Value.ConstantValue.Value);
                }
                else if (clause is IPatternCaseClauseOperation patternClause && patternClause.Guard is null)
                {
                    if (patternClause.Pattern is IDiscardPatternOperation)
                    {
                        hasCatchAll = true;
                    }
                    else
                    {
                        CollectEnumValues(patternClause.Pattern, covered);
                    }
                }
            }
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingEnumMembers(context, enumType, covered, switchStmt.Syntax.GetLocation());
    }

    private static void CollectEnumValues(IPatternOperation pattern, HashSet<object> covered)
    {
        switch (pattern)
        {
            case IConstantPatternOperation constant when constant.Value.ConstantValue is { HasValue: true, Value: not null }:
                covered.Add(constant.Value.ConstantValue.Value);
                break;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } orPattern:
                CollectEnumValues(orPattern.LeftPattern, covered);
                CollectEnumValues(orPattern.RightPattern, covered);
                break;
        }
    }

    private static void ReportMissingEnumMembers(
        OperationAnalysisContext context,
        INamedTypeSymbol enumType,
        HashSet<object> covered,
        Location location)
    {
        var missing = new List<string>();
        foreach (ISymbol member in enumType.GetMembers())
        {
            if (member is IFieldSymbol field && field.HasConstantValue && field.ConstantValue is not null)
            {
                if (!covered.Contains(field.ConstantValue))
                {
                    missing.Add($"'{field.Name}'");
                }
            }
        }

        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ExhaustiveEnumRule,
                location,
                enumType.Name,
                string.Join(", ", missing)));
        }
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? optionType,
        INamedTypeSymbol? scopeGuardType)
    {
        var invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol method = invocation.TargetMethod;

        // FE0401: Unwrap / Expect on Result<T, E> or Option<T>
        if (UnwrapMethodNames.Contains(method.Name) && method.ContainingType is INamedTypeSymbol containing)
        {
            INamedTypeSymbol original = containing.OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(original, resultType) ||
                SymbolEqualityComparer.Default.Equals(original, optionType))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UnwrapUsedRule,
                    invocation.Syntax.GetLocation(),
                    method.Name,
                    containing.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                return;
            }
        }

        // FE0403: Capturing lambda in ScopeGuard.Defer(Action)
        if (scopeGuardType is not null &&
            method.Name == "Defer" &&
            method.Parameters.Length == 1 &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, scopeGuardType) &&
            invocation.Arguments.Length == 1)
        {
            IOperation argValue = invocation.Arguments[0].Value;
            while (argValue is IConversionOperation conv)
            {
                argValue = conv.Operand;
            }

            if (argValue is IDelegateCreationOperation { Target: IAnonymousFunctionOperation anon } &&
                anon.SemanticModel is not null)
            {
                DataFlowAnalysis? dataFlow = anon.SemanticModel.AnalyzeDataFlow(anon.Syntax);
                if (dataFlow is { Succeeded: true } && dataFlow.CapturedInside.Length > 0)
                {
                    string capturedNames = string.Join(", ", dataFlow.CapturedInside.Select(static s => $"'{s.Name}'"));
                    context.ReportDiagnostic(Diagnostic.Create(
                        CapturingScopeGuardClosureRule,
                        anon.Syntax.GetLocation(),
                        capturedNames));
                }
            }
        }
    }

    private static void AnalyzeThrow(
        OperationAnalysisContext context,
        INamedTypeSymbol? noThrowAttr,
        INamedTypeSymbol? resultType)
    {
        if (context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        bool isNoThrow = noThrowAttr is not null && HasAttribute(method, noThrowAttr);
        bool returnsResult = resultType is not null &&
            method.ReturnType is INamedTypeSymbol ret &&
            SymbolEqualityComparer.Default.Equals(ret.OriginalDefinition, resultType);

        if (!isNoThrow && !returnsResult)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ThrowInResultOrNoThrowRule,
            context.Operation.Syntax.GetLocation(),
            $"{method.Name}()"));
    }

    private static void AnalyzeDefaultOrCreation(
        OperationAnalysisContext context,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? unionAttr)
    {
        ITypeSymbol? targetType = context.Operation switch
        {
            IDefaultValueOperation def => def.Type,
            IObjectCreationOperation { Arguments.Length: 0 } creation => creation.Type,
            _ => null,
        };

        if (targetType is not INamedTypeSymbol namedType)
        {
            return;
        }

        // Ignore compiler-synthesized default expressions (e.g., optional parameter defaults or generated code)
        if (context.Operation.IsImplicit)
        {
            return;
        }

        bool isResult = resultType is not null &&
            SymbolEqualityComparer.Default.Equals(namedType.OriginalDefinition, resultType);
        bool isUnion = unionAttr is not null && HasAttribute(namedType, unionAttr);

        if (!isResult && !isUnion)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            UninitializedDefaultRule,
            context.Operation.Syntax.GetLocation(),
            namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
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
