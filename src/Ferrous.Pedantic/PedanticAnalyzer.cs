using System.Collections.Immutable;
using Ferrous.Pedantic.Checkers;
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
    public const string ExhaustiveEnumDiagnosticId = FerrousDiagnostics.NonExhaustiveSwitch;

    /// <summary>Diagnostic ID for calling <c>Unwrap</c>/<c>Expect</c> on <c>Result</c> or <c>Option</c>.</summary>
    public const string UnwrapUsedDiagnosticId = FerrousDiagnostics.UnwrapUsed;

    /// <summary>Diagnostic ID for throwing exceptions inside <c>[NoThrow]</c> or <c>Result</c>-returning methods.</summary>
    public const string ThrowInResultOrNoThrowDiagnosticId = FerrousDiagnostics.ThrowInNoThrow;

    /// <summary>Diagnostic ID for capturing lambdas passed to <c>ScopeGuard.Defer(Action)</c>.</summary>
    public const string CapturingScopeGuardClosureDiagnosticId = FerrousDiagnostics.CapturingScopeGuardClosure;

    /// <summary>Diagnostic ID for default-initializing <c>Result&lt;T, TError&gt;</c>, <c>[DiscriminatedUnion]</c>, or <c>[NoDefault]</c> structs.</summary>
    public const string UninitializedDefaultDiagnosticId = FerrousDiagnostics.DefaultValueForbidden;

    /// <summary>Diagnostic ID for locking on <c>this</c>, <c>typeof(...)</c>, or <c>string</c> instances.</summary>
    public const string UnsafeLockTargetDiagnosticId = FerrousDiagnostics.UnsafeLockTarget;

    /// <summary>Diagnostic ID for using the null-forgiving operator (<c>!</c>).</summary>
    public const string NullForgivingOperatorDiagnosticId = FerrousDiagnostics.NullForgivingOperator;

    /// <summary>Diagnostic ID for <c>async void</c> methods and lambdas.</summary>
    public const string AsyncVoidDiagnosticId = FerrousDiagnostics.AsyncVoid;

    /// <summary>Diagnostic ID for unawaited <c>Task</c>/<c>ValueTask</c> expression statements.</summary>
    public const string UnawaitedTaskDiagnosticId = FerrousDiagnostics.UnawaitedTask;

    /// <summary>Diagnostic ID for blocking sync-over-async calls inside <c>async</c> methods.</summary>
    public const string SyncOverAsyncDiagnosticId = FerrousDiagnostics.SyncOverAsync;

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
        messageFormat: "null-forgiving operator '!' suppresses compile-time null safety on '{0}'; help: {1}",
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
                opContext => SwitchExhaustivenessChecker.AnalyzeSwitchExpression(opContext, ExhaustiveEnumRule, exhaustiveAttr, closedAttr, runtimeClosedAttr),
                OperationKind.SwitchExpression);

            compilationContext.RegisterOperationAction(
                opContext => SwitchExhaustivenessChecker.AnalyzeSwitchStatement(opContext, ExhaustiveEnumRule, exhaustiveAttr, closedAttr, runtimeClosedAttr),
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
                symContext => AsyncPedanticChecker.AnalyzeAsyncVoidMethod(symContext, AsyncVoidRule),
                SymbolKind.Method);

            compilationContext.RegisterOperationAction(
                opContext => AsyncPedanticChecker.AnalyzeAsyncVoidLambda(opContext, AsyncVoidRule),
                OperationKind.AnonymousFunction);

            var taskObservationTracker = new AsyncPedanticChecker.TaskObservationTracker();

            compilationContext.RegisterOperationBlockAction(
                blockContext => AsyncPedanticChecker.RecordMethodTaskObservation(blockContext, taskObservationTracker));

            compilationContext.RegisterOperationAction(
                opContext => AsyncPedanticChecker.AnalyzeUnawaitedTask(opContext, UnawaitedTaskRule, taskObservationTracker),
                OperationKind.ExpressionStatement);

            compilationContext.RegisterCompilationEndAction(
                endContext => AsyncPedanticChecker.ReportPendingUnawaitedTasks(endContext, UnawaitedTaskRule, taskObservationTracker));

            compilationContext.RegisterOperationAction(
                opContext => AsyncPedanticChecker.AnalyzeSyncOverAsyncProperty(opContext, SyncOverAsyncRule),
                OperationKind.PropertyReference);
        });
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
        if (AsyncPedanticChecker.TryReportSyncOverAsyncInvocation(context, invocation, SyncOverAsyncRule))
        {
            return;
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
        if (!PedanticSymbolHelpers.IsInNoThrowOrResultMethod(context.ContainingSymbol, noThrowAttr, resultType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            ThrowInResultOrNoThrowRule,
            context.Operation.Syntax.GetLocation(),
            $"{context.ContainingSymbol.Name}()"));
    }

    private static void AnalyzeDefaultOrCreation(
        OperationAnalysisContext context,
        INamedTypeSymbol? resultType,
        INamedTypeSymbol? unionAttr,
        INamedTypeSymbol? noDefaultAttr)
    {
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
        bool isUnion = unionAttr is not null && PedanticSymbolHelpers.HasAttribute(namedType, unionAttr);
        bool isNoDefault = noDefaultAttr is not null && PedanticSymbolHelpers.HasAttribute(namedType, noDefaultAttr);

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
        if (IsInsideExpressionTree(context.Node, context.SemanticModel, context.CancellationToken))
        {
            return;
        }

        string help = IsTryOutNullSentinel(context.Node, context.ContainingSymbol, context.SemanticModel, context.CancellationToken)
            ? "annotate the 'out' parameter with '[MaybeNullWhen(false)]' instead of suppressing nullability with '!'"
            : "validate for null explicitly, use pattern matching, or return 'Option<T>'";

        context.ReportDiagnostic(Diagnostic.Create(
            NullForgivingOperatorRule,
            context.Node.GetLocation(),
            context.Node.ToString(),
            help));
    }

    private static bool IsInsideExpressionTree(SyntaxNode node, SemanticModel semanticModel, CancellationToken ct)
    {
        for (SyntaxNode? cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax lambda)
            {
                if (IsExpressionTreeType(semanticModel.GetTypeInfo(lambda, ct).ConvertedType))
                {
                    return true;
                }
            }
            else if (cur is Microsoft.CodeAnalysis.CSharp.Syntax.QueryClauseSyntax
                or Microsoft.CodeAnalysis.CSharp.Syntax.SelectOrGroupClauseSyntax)
            {
                if (IsQueryClauseExpressionTree(cur, semanticModel, ct))
                {
                    return true;
                }
            }
            else if (cur is Microsoft.CodeAnalysis.CSharp.Syntax.MemberDeclarationSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool IsQueryClauseExpressionTree(SyntaxNode clause, SemanticModel semanticModel, CancellationToken ct)
    {
        if (clause is Microsoft.CodeAnalysis.CSharp.Syntax.QueryClauseSyntax queryClause)
        {
            QueryClauseInfo info = semanticModel.GetQueryClauseInfo(queryClause, ct);
            if (HasExpressionTreeParameter(info.OperationInfo.Symbol as IMethodSymbol)
                || HasExpressionTreeParameter(info.CastInfo.Symbol as IMethodSymbol))
            {
                return true;
            }
        }
        else if (clause is Microsoft.CodeAnalysis.CSharp.Syntax.SelectOrGroupClauseSyntax selectOrGroup)
        {
            if (HasExpressionTreeParameter(semanticModel.GetSymbolInfo(selectOrGroup, ct).Symbol as IMethodSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExpressionTreeParameter(IMethodSymbol? method)
    {
        if (method is null)
        {
            return false;
        }

        foreach (IParameterSymbol param in method.Parameters)
        {
            if (IsExpressionTreeType(param.Type))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExpressionTreeType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { OriginalDefinition.MetadataName: "Expression`1" } named
            && named.ContainingNamespace?.ToDisplayString() == "System.Linq.Expressions";
    }

    private static bool IsTryOutNullSentinel(
        SyntaxNode node,
        ISymbol? containingSymbol,
        SemanticModel semanticModel,
        CancellationToken ct)
    {
        if (containingSymbol is not IMethodSymbol { ReturnType.SpecialType: SpecialType.System_Boolean })
        {
            return false;
        }

        if (node is not Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax postfix)
        {
            return false;
        }

        // Pattern 1: outParam = null!; or outParam = default!;
        if (postfix.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assign
            && assign.Right == postfix
            && postfix.Operand is Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax
            {
                RawKind: (int)SyntaxKind.NullLiteralExpression or (int)SyntaxKind.DefaultLiteralExpression,
            }
                or Microsoft.CodeAnalysis.CSharp.Syntax.DefaultExpressionSyntax)
        {
            ISymbol? targetSymbol = semanticModel.GetSymbolInfo(assign.Left, ct).Symbol;
            if (targetSymbol is IParameterSymbol { RefKind: RefKind.Out })
            {
                return true;
            }
        }

        // Pattern 2: TryGetValue(key, out next!)
        if (postfix.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ArgumentSyntax arg
            && arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))
        {
            ISymbol? argSymbol = semanticModel.GetSymbolInfo(postfix.Operand, ct).Symbol;
            if (argSymbol is IParameterSymbol { RefKind: RefKind.Out })
            {
                return true;
            }
        }

        return false;
    }
}
