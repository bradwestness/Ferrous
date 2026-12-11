using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class AsyncPedanticChecker
{
    public static void AnalyzeAsyncVoidMethod(SymbolAnalysisContext context, DiagnosticDescriptor asyncVoidRule)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (!method.IsAsync || !method.ReturnsVoid || method.IsImplicitlyDeclared)
        {
            return;
        }

        Location loc = method.Locations.Length > 0 ? method.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            asyncVoidRule,
            loc,
            $"method '{method.Name}()'"));
    }

    public static void AnalyzeAsyncVoidLambda(OperationAnalysisContext context, DiagnosticDescriptor asyncVoidRule)
    {
        var lambda = (IAnonymousFunctionOperation)context.Operation;
        if (lambda.Symbol.IsAsync && lambda.Symbol.ReturnsVoid)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                asyncVoidRule,
                lambda.Syntax.GetLocation(),
                "lambda"));
        }
    }

    public static void RecordMethodTaskObservation(
        OperationBlockAnalysisContext context,
        TaskObservationTracker tracker)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        IMethodSymbol origMethod = method.OriginalDefinition;
        foreach (IOperation block in context.OperationBlocks)
        {
            foreach (IOperation op in block.DescendantsAndSelf())
            {
                if (IsTaskStoreOperation(op))
                {
                    tracker.MarkObserving(origMethod);
                    return;
                }

                if (op is IInvocationOperation inv)
                {
                    if (IsFaultObservingContinuation(inv) || IsCollectionOrInterlockedTaskStore(inv))
                    {
                        tracker.MarkObserving(origMethod);
                        return;
                    }

                    if (!inv.TargetMethod.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty
                        && HasTaskOrTcsArgument(inv))
                    {
                        tracker.RecordDelegation(origMethod, inv.TargetMethod.OriginalDefinition);
                    }
                }
            }
        }
    }

    public static void AnalyzeUnawaitedTask(
        OperationAnalysisContext context,
        DiagnosticDescriptor unawaitedTaskRule,
        TaskObservationTracker tracker)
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

        if (expr is IAwaitOperation awaitOp && IsTaskWhenAnyAwait(awaitOp))
        {
            return;
        }

        if (expr.Type is not INamedTypeSymbol namedType || !IsTaskLike(namedType))
        {
            return;
        }

        string typeName = namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (expr is IInvocationOperation inv)
        {
            if (IsFaultObservingContinuation(inv) || IsInterlockedSwap(inv))
            {
                return;
            }

            if (!inv.TargetMethod.OriginalDefinition.DeclaringSyntaxReferences.IsEmpty)
            {
                tracker.AddPending(
                    statement.Syntax.GetLocation(),
                    typeName,
                    $"{inv.TargetMethod.Name}()",
                    inv.TargetMethod.OriginalDefinition);
                return;
            }
        }

        string exprName = expr is IInvocationOperation fallbackInv
            ? $"{fallbackInv.TargetMethod.Name}()"
            : expr.Syntax.ToString();

        context.ReportDiagnostic(Diagnostic.Create(
            unawaitedTaskRule,
            statement.Syntax.GetLocation(),
            typeName,
            exprName));
    }

    private static bool IsTaskWhenAnyAwait(IAwaitOperation awaitOp)
    {
        IOperation operand = awaitOp.Operation;
        while (operand is IConversionOperation conv)
        {
            operand = conv.Operand;
        }

        if (operand is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: not null } configureAwait)
        {
            operand = configureAwait.Instance;
            while (operand is IConversionOperation conv)
            {
                operand = conv.Operand;
            }
        }

        return operand is IInvocationOperation { TargetMethod.Name: "WhenAny" } whenAny
            && whenAny.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.Tasks.Task";
    }

    private static bool IsInterlockedSwap(IInvocationOperation inv)
        => inv.TargetMethod.Name is "CompareExchange" or "Exchange"
            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.Interlocked";

    public static void ReportPendingUnawaitedTasks(
        CompilationAnalysisContext context,
        DiagnosticDescriptor unawaitedTaskRule,
        TaskObservationTracker tracker)
    {
        foreach (PendingUnawaitedTask pending in tracker.Pending)
        {
            if (tracker.IsObserved(pending.Callee))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                unawaitedTaskRule,
                pending.Location,
                pending.TypeName,
                pending.ExpressionName));
        }
    }

    public static bool TryReportSyncOverAsyncInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        DiagnosticDescriptor syncOverAsyncRule)
    {
        if (!IsInsideAsyncContext(context.Operation, context.ContainingSymbol))
        {
            return false;
        }

        string? blockingName = GetSyncOverAsyncCallName(invocation.TargetMethod);
        if (blockingName is null)
        {
            return false;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            syncOverAsyncRule,
            invocation.Syntax.GetLocation(),
            blockingName));
        return true;
    }

    public static void AnalyzeSyncOverAsyncProperty(OperationAnalysisContext context, DiagnosticDescriptor syncOverAsyncRule)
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
                syncOverAsyncRule,
                propRef.Syntax.GetLocation(),
                $"{containing.Name}.Result"));
        }
    }

    private static bool IsTaskStoreOperation(IOperation op)
    {
        return op is ISimpleAssignmentOperation assign
            && assign.Target is IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation
            && IsTaskOrTcsType(assign.Value.Type);
    }

    private static bool IsCollectionOrInterlockedTaskStore(IInvocationOperation inv)
    {
        return inv.TargetMethod.Name is "Add" or "TryAdd" or "Enqueue" or "Push" or "GetOrAdd" or "AddOrUpdate" or "TryUpdate" or "Exchange" or "CompareExchange"
            && HasTaskOrTcsArgument(inv);
    }

    private static bool HasTaskOrTcsArgument(IInvocationOperation inv)
    {
        foreach (IArgumentOperation arg in inv.Arguments)
        {
            if (IsTaskOrTcsType(arg.Value.Type))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFaultObservingContinuation(IInvocationOperation inv)
    {
        if (inv.TargetMethod.Name != "ContinueWith")
        {
            return false;
        }

        foreach (IArgumentOperation arg in inv.Arguments)
        {
            if (arg.Syntax.ToString().Contains("OnlyOnFaulted", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTaskOrTcsType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        if (IsTaskLike(named))
        {
            return true;
        }

        string orig = named.OriginalDefinition.ToDisplayString();
        return orig is "System.Threading.Tasks.TaskCompletionSource"
            or "System.Threading.Tasks.TaskCompletionSource<TResult>";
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

    internal readonly struct PendingUnawaitedTask(
        Location location,
        string typeName,
        string expressionName,
        IMethodSymbol callee)
    {
        public Location Location { get; } = location;

        public string TypeName { get; } = typeName;

        public string ExpressionName { get; } = expressionName;

        public IMethodSymbol Callee { get; } = callee;
    }

    internal sealed class TaskObservationTracker
    {
        private readonly ConcurrentDictionary<IMethodSymbol, byte> _observingMethods = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> _delegations = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentBag<PendingUnawaitedTask> _pending = [];

        public IEnumerable<PendingUnawaitedTask> Pending => _pending;

        public void MarkObserving(IMethodSymbol method) => _observingMethods[method] = 0;

        public void RecordDelegation(IMethodSymbol caller, IMethodSymbol callee)
        {
            ConcurrentBag<IMethodSymbol> bag = _delegations.GetOrAdd(caller, static _ => []);
            bag.Add(callee);
        }

        public void AddPending(Location location, string typeName, string expressionName, IMethodSymbol callee)
            => _pending.Add(new PendingUnawaitedTask(location, typeName, expressionName, callee));

        public bool IsObserved(IMethodSymbol method)
        {
            if (_observingMethods.ContainsKey(method))
            {
                return true;
            }

            if (_delegations.TryGetValue(method, out ConcurrentBag<IMethodSymbol>? helpers))
            {
                foreach (IMethodSymbol helper in helpers)
                {
                    if (_observingMethods.ContainsKey(helper))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
