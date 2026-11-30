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

    public static void AnalyzeUnawaitedTask(OperationAnalysisContext context, DiagnosticDescriptor unawaitedTaskRule)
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
            unawaitedTaskRule,
            statement.Syntax.GetLocation(),
            namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            exprName));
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
}
