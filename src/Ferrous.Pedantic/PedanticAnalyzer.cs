using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic;

/// <summary>
/// Clippy-style pedantic Roslyn diagnostic analyzer enforcing Rust-inspired safety and zero-allocation lints
/// (<c>FE0400</c>–<c>FE0409</c>).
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

    /// <summary>Diagnostic ID for default-initializing <c>Result&lt;T, TError&gt;</c>, <c>[DiscriminatedUnion]</c>, or <c>[NoDefault]</c> structs.</summary>
    public const string UninitializedDefaultDiagnosticId = "FE0404";

    /// <summary>Diagnostic ID for locking on <c>this</c>, <c>typeof(...)</c>, or <c>string</c> instances.</summary>
    public const string UnsafeLockTargetDiagnosticId = "FE0405";

    /// <summary>Diagnostic ID for using the null-forgiving operator (<c>!</c>).</summary>
    public const string NullForgivingOperatorDiagnosticId = "FE0406";

    /// <summary>Diagnostic ID for <c>async void</c> methods and lambdas.</summary>
    public const string AsyncVoidDiagnosticId = "FE0407";

    /// <summary>Diagnostic ID for unawaited <c>Task</c>/<c>ValueTask</c> expression statements.</summary>
    public const string UnawaitedTaskDiagnosticId = "FE0408";

    /// <summary>Diagnostic ID for blocking sync-over-async calls inside <c>async</c> methods.</summary>
    public const string SyncOverAsyncDiagnosticId = "FE0409";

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
        title: "Uninitialized Result, discriminated union, or [NoDefault] struct",
        messageFormat: "default-initialized '{0}' is invalid; help: construct it via a factory method or parameterized constructor instead of 'default' or parameterless 'new()'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Result<T, TError>, [DiscriminatedUnion], and [NoDefault] structs cannot be default-initialized.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnsafeLockTargetRule = new(
        id: UnsafeLockTargetDiagnosticId,
        title: "Avoid locking on this, Type, or string",
        messageFormat: "locking on '{0}' risks cross-component deadlocks; help: use a private 'System.Threading.Lock' field or data-owning 'Mutex<T>' instead",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Locking on publicly visible or interned objects such as 'this', 'typeof(...)', or strings can cause deadlocks.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor NullForgivingOperatorRule = new(
        id: NullForgivingOperatorDiagnosticId,
        title: "Avoid null-forgiving operator '!'",
        messageFormat: "null-forgiving operator '!' suppresses compile-time null safety on '{0}'; help: validate for null explicitly, use pattern matching, or return 'Option<T>'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Using the null-forgiving operator ('!') bypasses nullable reference type analysis and can introduce NullReferenceException at runtime.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor AsyncVoidRule = new(
        id: AsyncVoidDiagnosticId,
        title: "Avoid async void methods and lambdas",
        messageFormat: "'async void' {0} cannot be awaited and crashes the process on unhandled exceptions; help: return 'Task' or 'ValueTask' instead",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Async void methods and lambdas cannot be awaited and propagate unhandled exceptions directly to the SynchronizationContext or ThreadPool.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor UnawaitedTaskRule = new(
        id: UnawaitedTaskDiagnosticId,
        title: "Unawaited Task or ValueTask",
        messageFormat: "unawaited '{0}' returned by '{1}' silently discards completion and exceptions; help: await it, return it, or explicitly discard with '_ = ...'",
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Ignoring a returned Task or ValueTask in synchronous or asynchronous code silently drops exceptions and completion.",
        helpLinkUri: HelpLinkUri);

    private static readonly DiagnosticDescriptor SyncOverAsyncRule = new(
        id: SyncOverAsyncDiagnosticId,
        title: "Avoid blocking sync-over-async calls inside async methods",
        messageFormat: "blocking call '{0}' inside an async method risks deadlocks and thread-pool starvation; help: use 'await' or 'await Task.Delay(...)' instead",
        category: "Concurrency",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Calling .Result, .Wait(), .GetResult(), or Thread.Sleep inside an async method blocks threads and can deadlock.",
        helpLinkUri: HelpLinkUri);

    private static readonly HashSet<string> UnwrapMethodNames = ["Unwrap", "UnwrapErr", "Expect", "ExpectErr"];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [
            ExhaustiveEnumRule,
            UnwrapUsedRule,
            ThrowInResultOrNoThrowRule,
            CapturingScopeGuardClosureRule,
            UninitializedDefaultRule,
            UnsafeLockTargetRule,
            NullForgivingOperatorRule,
            AsyncVoidRule,
            UnawaitedTaskRule,
            SyncOverAsyncRule,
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
            Compilation compilation = compilationContext.Compilation;
            INamedTypeSymbol? exhaustiveAttr = compilation.GetTypeByMetadataName("Ferrous.ExhaustiveAttribute");
            INamedTypeSymbol? closedAttr = compilation.GetTypeByMetadataName("Ferrous.ClosedAttribute");
            INamedTypeSymbol? runtimeClosedAttr = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.IsClosedTypeAttribute");
            INamedTypeSymbol? noThrowAttr = compilation.GetTypeByMetadataName("Ferrous.NoThrowAttribute");
            INamedTypeSymbol? noDefaultAttr = compilation.GetTypeByMetadataName("Ferrous.NoDefaultAttribute");
            INamedTypeSymbol? unionAttr = compilation.GetTypeByMetadataName("Ferrous.DiscriminatedUnionAttribute");
            INamedTypeSymbol? resultType = compilation.GetTypeByMetadataName("Ferrous.Results.Result`2");
            INamedTypeSymbol? optionType = compilation.GetTypeByMetadataName("Ferrous.Results.Option`1");
            INamedTypeSymbol? scopeGuardType = compilation.GetTypeByMetadataName("Ferrous.Guard.ScopeGuard");

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchExpression(opContext, exhaustiveAttr, closedAttr, runtimeClosedAttr),
                OperationKind.SwitchExpression);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeSwitchStatement(opContext, exhaustiveAttr, closedAttr, runtimeClosedAttr),
                OperationKind.Switch);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, resultType, optionType, scopeGuardType),
                OperationKind.Invocation);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeThrow(opContext, noThrowAttr, resultType),
                OperationKind.Throw);

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeDefaultOrCreation(opContext, resultType, unionAttr, noDefaultAttr),
                OperationKind.DefaultValue,
                OperationKind.ObjectCreation,
                OperationKind.ArrayCreation);

            compilationContext.RegisterOperationAction(
                AnalyzeLock,
                OperationKind.Lock);

            compilationContext.RegisterSyntaxNodeAction(
                AnalyzeNullForgiving,
                SyntaxKind.SuppressNullableWarningExpression);

            compilationContext.RegisterSymbolAction(
                AnalyzeAsyncVoidMethod,
                SymbolKind.Method);

            compilationContext.RegisterOperationAction(
                AnalyzeAsyncVoidLambda,
                OperationKind.AnonymousFunction);

            compilationContext.RegisterOperationAction(
                AnalyzeUnawaitedTask,
                OperationKind.ExpressionStatement);

            compilationContext.RegisterOperationAction(
                AnalyzeSyncOverAsyncProperty,
                OperationKind.PropertyReference);
        });
    }

    private static void AnalyzeSwitchExpression(
        OperationAnalysisContext context,
        INamedTypeSymbol? exhaustiveAttr,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchExpr = (ISwitchExpressionOperation)context.Operation;
        if (switchExpr.Value.Type is not INamedTypeSymbol targetType)
        {
            return;
        }

        if (targetType.TypeKind != TypeKind.Enum)
        {
            if (IsClosedHierarchy(targetType, closedAttr, runtimeClosedAttr))
            {
                AnalyzeClosedHierarchySwitchExpression(context, switchExpr, targetType, exhaustiveAttr);
            }

            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(targetType, exhaustiveAttr);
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

        ReportMissingEnumMembers(context, targetType, covered, switchExpr.Syntax.GetLocation());
    }

    private static void AnalyzeSwitchStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol? exhaustiveAttr,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        var switchStmt = (ISwitchOperation)context.Operation;
        if (switchStmt.Value.Type is not INamedTypeSymbol targetType)
        {
            return;
        }

        if (targetType.TypeKind != TypeKind.Enum)
        {
            if (IsClosedHierarchy(targetType, closedAttr, runtimeClosedAttr))
            {
                AnalyzeClosedHierarchySwitchStatement(context, switchStmt, targetType, exhaustiveAttr);
            }

            return;
        }

        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(targetType, exhaustiveAttr);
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

        ReportMissingEnumMembers(context, targetType, covered, switchStmt.Syntax.GetLocation());
    }

    private static void AnalyzeClosedHierarchySwitchExpression(
        OperationAnalysisContext context,
        ISwitchExpressionOperation switchExpr,
        INamedTypeSymbol baseType,
        INamedTypeSymbol? exhaustiveAttr)
    {
        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(baseType, exhaustiveAttr);
        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        bool hasCatchAll = false;

        foreach (ISwitchExpressionArmOperation arm in switchExpr.Arms)
        {
            if (arm.Guard is not null)
            {
                continue;
            }

            if (arm.Pattern is IDiscardPatternOperation)
            {
                hasCatchAll = true;
                continue;
            }

            CollectPatternTypes(arm.Pattern, covered);
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingSubtypes(context, baseType, covered, switchExpr.Syntax.GetLocation());
    }

    private static void AnalyzeClosedHierarchySwitchStatement(
        OperationAnalysisContext context,
        ISwitchOperation switchStmt,
        INamedTypeSymbol baseType,
        INamedTypeSymbol? exhaustiveAttr)
    {
        bool requireExplicit = exhaustiveAttr is not null && HasAttribute(baseType, exhaustiveAttr);
        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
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

                if (clause is IPatternCaseClauseOperation patternClause && patternClause.Guard is null)
                {
                    if (patternClause.Pattern is IDiscardPatternOperation)
                    {
                        hasCatchAll = true;
                    }
                    else
                    {
                        CollectPatternTypes(patternClause.Pattern, covered);
                    }
                }
            }
        }

        if (hasCatchAll && !requireExplicit)
        {
            return;
        }

        ReportMissingSubtypes(context, baseType, covered, switchStmt.Syntax.GetLocation());
    }

    private static void CollectPatternTypes(IPatternOperation pattern, HashSet<ITypeSymbol> covered)
    {
        switch (pattern)
        {
            case ITypePatternOperation typePattern:
                covered.Add(typePattern.MatchedType);
                break;
            case IDeclarationPatternOperation declPattern when declPattern.MatchedType is not null:
                covered.Add(declPattern.MatchedType);
                break;
            case IRecursivePatternOperation recPattern when recPattern.MatchedType is not null:
                covered.Add(recPattern.MatchedType);
                break;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } orPattern:
                CollectPatternTypes(orPattern.LeftPattern, covered);
                CollectPatternTypes(orPattern.RightPattern, covered);
                break;
        }
    }

    private static void ReportMissingSubtypes(
        OperationAnalysisContext context,
        INamedTypeSymbol baseType,
        HashSet<ITypeSymbol> covered,
        Location location)
    {
        var derived = new List<INamedTypeSymbol>();
        CollectDerivedTypes(baseType.ContainingAssembly.GlobalNamespace, baseType, derived);
        if (derived.Count == 0)
        {
            return;
        }

        var missing = new List<string>();
        foreach (INamedTypeSymbol sub in derived)
        {
            bool handled = false;
            for (INamedTypeSymbol? cur = sub; cur is not null; cur = cur.BaseType)
            {
                if (covered.Contains(cur) || covered.Contains(cur.OriginalDefinition))
                {
                    handled = true;
                    break;
                }
            }

            if (!handled)
            {
                missing.Add($"'{sub.Name}'");
            }
        }

        if (missing.Count > 0)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                ExhaustiveEnumRule,
                location,
                baseType.Name,
                string.Join(", ", missing)));
        }
    }

    private static void CollectDerivedTypes(
        INamespaceOrTypeSymbol container,
        INamedTypeSymbol baseType,
        List<INamedTypeSymbol> results)
    {
        if (container is INamespaceSymbol ns)
        {
            foreach (INamespaceSymbol childNs in ns.GetNamespaceMembers())
            {
                CollectDerivedTypes(childNs, baseType, results);
            }

            foreach (INamedTypeSymbol type in ns.GetTypeMembers())
            {
                CollectDerivedTypes(type, baseType, results);
            }
        }
        else if (container is INamedTypeSymbol named)
        {
            if (!named.IsAbstract && DerivesFrom(named, baseType))
            {
                results.Add(named);
            }

            foreach (INamedTypeSymbol nested in named.GetTypeMembers())
            {
                CollectDerivedTypes(nested, baseType, results);
            }
        }
    }

    private static bool IsClosedHierarchy(
        INamedTypeSymbol type,
        INamedTypeSymbol? closedAttr,
        INamedTypeSymbol? runtimeClosedAttr)
    {
        if (!type.IsAbstract)
        {
            return false;
        }

        return (closedAttr is not null && HasAttribute(type, closedAttr))
            || (runtimeClosedAttr is not null && HasAttribute(type, runtimeClosedAttr));
    }

    private static bool DerivesFrom(INamedTypeSymbol candidate, INamedTypeSymbol baseType)
    {
        for (INamedTypeSymbol? cur = candidate.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(cur.OriginalDefinition, baseType.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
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

        // FE0409: Sync-over-async blocking invocations inside async methods
        if (IsInsideAsyncContext(context.Operation, context.ContainingSymbol))
        {
            string? blockingName = GetSyncOverAsyncCallName(method);
            if (blockingName is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    SyncOverAsyncRule,
                    invocation.Syntax.GetLocation(),
                    blockingName));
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
        INamedTypeSymbol? unionAttr,
        INamedTypeSymbol? noDefaultAttr)
    {
        // Ignore compiler-synthesized default expressions (e.g., optional parameter defaults or generated code)
        if (context.Operation.IsImplicit)
        {
            return;
        }

        ITypeSymbol? targetType = context.Operation switch
        {
            IDefaultValueOperation def => def.Type,
            IObjectCreationOperation { Arguments.Length: 0 } creation => creation.Type,
            IArrayCreationOperation { Initializer: null } arr when arr.Type is IArrayTypeSymbol arrayType => arrayType.ElementType,
            _ => null,
        };

        if (targetType is not INamedTypeSymbol namedType)
        {
            return;
        }

        bool isResult = resultType is not null &&
            SymbolEqualityComparer.Default.Equals(namedType.OriginalDefinition, resultType);
        bool isUnion = unionAttr is not null && HasAttribute(namedType, unionAttr);
        bool isNoDefault = noDefaultAttr is not null && HasAttribute(namedType, noDefaultAttr);

        if (!isResult && !isUnion && !isNoDefault)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            UninitializedDefaultRule,
            context.Operation.Syntax.GetLocation(),
            namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
    }

    private static void AnalyzeLock(OperationAnalysisContext context)
    {
        var lockOp = (ILockOperation)context.Operation;
        IOperation locked = lockOp.LockedValue;
        while (locked is IConversionOperation conv)
        {
            locked = conv.Operand;
        }

        string? badTarget = locked switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => "this",
            ITypeOfOperation => locked.Syntax.ToString(),
            _ when locked.Type?.SpecialType == SpecialType.System_String => locked.Syntax.ToString(),
            _ when locked.Type?.ToDisplayString() == "System.Type" => locked.Syntax.ToString(),
            _ => null,
        };

        if (badTarget is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                UnsafeLockTargetRule,
                locked.Syntax.GetLocation(),
                badTarget));
        }
    }

    private static void AnalyzeNullForgiving(SyntaxNodeAnalysisContext context)
    {
        context.ReportDiagnostic(Diagnostic.Create(
            NullForgivingOperatorRule,
            context.Node.GetLocation(),
            context.Node.ToString()));
    }

    private static void AnalyzeAsyncVoidMethod(SymbolAnalysisContext context)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (!method.IsAsync || !method.ReturnsVoid || method.IsImplicitlyDeclared)
        {
            return;
        }

        Location loc = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            AsyncVoidRule,
            loc,
            $"method '{method.Name}()'"));
    }

    private static void AnalyzeAsyncVoidLambda(OperationAnalysisContext context)
    {
        var lambda = (IAnonymousFunctionOperation)context.Operation;
        if (lambda.Symbol.IsAsync && lambda.Symbol.ReturnsVoid)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                AsyncVoidRule,
                lambda.Syntax.GetLocation(),
                "lambda"));
        }
    }

    private static void AnalyzeUnawaitedTask(OperationAnalysisContext context)
    {
        var statement = (IExpressionStatementOperation)context.Operation;
        IOperation expr = statement.Operation;
        if (expr is IAssignmentOperation)
        {
            return;
        }

        while (expr is IConversionOperation conv)
        {
            expr = conv.Operand;
        }

        if (expr.Type is not INamedTypeSymbol namedType || !IsTaskLike(namedType))
        {
            return;
        }

        string exprName = expr is IInvocationOperation inv
            ? $"{inv.TargetMethod.Name}()"
            : expr.Syntax.ToString();

        context.ReportDiagnostic(Diagnostic.Create(
            UnawaitedTaskRule,
            statement.Syntax.GetLocation(),
            namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            exprName));
    }

    private static void AnalyzeSyncOverAsyncProperty(OperationAnalysisContext context)
    {
        var propRef = (IPropertyReferenceOperation)context.Operation;
        if (propRef.Property.Name != "Result")
        {
            return;
        }

        if (!IsInsideAsyncContext(context.Operation, context.ContainingSymbol))
        {
            return;
        }

        if (propRef.Property.ContainingType is INamedTypeSymbol containing && IsTaskLike(containing))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                SyncOverAsyncRule,
                propRef.Syntax.GetLocation(),
                $"{containing.Name}.Result"));
        }
    }

    private static bool IsInsideAsyncContext(IOperation operation, ISymbol containingSymbol)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation anon)
            {
                return anon.Symbol.IsAsync;
            }

            if (current is ILocalFunctionOperation localFn)
            {
                return localFn.Symbol.IsAsync;
            }
        }

        return containingSymbol is IMethodSymbol method && method.IsAsync;
    }

    private static string? GetSyncOverAsyncCallName(IMethodSymbol method)
    {
        string? containing = method.ContainingType?.OriginalDefinition?.ToDisplayString();
        if (containing is null)
        {
            return null;
        }

        if (containing is "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<TResult>"
            && method.Name is "Wait" or "WaitAll" or "WaitAny")
        {
            return $"Task.{method.Name}()";
        }

        if (method.Name == "GetResult"
            && (containing.StartsWith("System.Runtime.CompilerServices.TaskAwaiter", StringComparison.Ordinal)
                || containing.StartsWith("System.Runtime.CompilerServices.ConfiguredTaskAwaitable", StringComparison.Ordinal)
                || containing.StartsWith("System.Runtime.CompilerServices.ValueTaskAwaiter", StringComparison.Ordinal)
                || containing.StartsWith("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable", StringComparison.Ordinal)))
        {
            return "GetAwaiter().GetResult()";
        }

        if (containing == "System.Threading.Thread" && method.Name == "Sleep")
        {
            return "Thread.Sleep()";
        }

        return null;
    }

    private static bool IsTaskLike(INamedTypeSymbol type)
    {
        string orig = type.OriginalDefinition.ToDisplayString();
        return orig is "System.Threading.Tasks.Task"
            or "System.Threading.Tasks.Task<TResult>"
            or "System.Threading.Tasks.ValueTask"
            or "System.Threading.Tasks.ValueTask<TResult>";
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
