using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Computes branch-sensitive ownership transfer out-states for <see cref="ResourceLeakAnalyzer"/>
/// (such as <c>if (!dict.TryAdd(key, disposable)) disposable.Dispose();</c>).
/// </summary>
internal static class ResourceLeakBranchHelper
{
    internal static (HashSet<ILocalSymbol> FallState, HashSet<ILocalSymbol> CondState) ComputeBranchOutStates(
        BasicBlock block,
        HashSet<ILocalSymbol> state,
        Func<IOperation, ILocalSymbol?> extractLocal)
    {
        if (block.BranchValue is null)
        {
            return (state, state);
        }

        if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
            && extractLocal(block.BranchValue) is { } retLocal)
        {
            state.Remove(retLocal);
            return (state, state);
        }

        if (block.ConditionalSuccessor is not null)
        {
            if (TryExtractTryAddTransferredLocal(block.BranchValue, extractLocal, out ILocalSymbol? tryAddLocal, out bool negated)
                && state.Contains(tryAddLocal!))
            {
                var withoutTransferred = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
                withoutTransferred.Remove(tryAddLocal!);
                bool trueMeansCond = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) ^ negated;
                return trueMeansCond ? (state, withoutTransferred) : (withoutTransferred, state);
            }

            if (TryExtractNullCheckLocal(block.BranchValue, extractLocal, out ILocalSymbol? nullCheckedLocal, out bool isNotNullCheck)
                && state.Contains(nullCheckedLocal!))
            {
                var withoutNull = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
                withoutNull.Remove(nullCheckedLocal!);
                bool nullMeansCond = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) ^ isNotNullCheck;
                return nullMeansCond ? (state, withoutNull) : (withoutNull, state);
            }
        }

        return (state, state);
    }

    internal static bool IsHttpClientResponseCreation(IOperation value, ITypeSymbol localType)
    {
        if (localType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() != "System.Net.Http.HttpResponseMessage")
        {
            return false;
        }

        IOperation current = UnwrapAsync(value);
        return current is IInvocationOperation inv
            && inv.TargetMethod.ContainingType?.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() == "System.Net.Http.HttpClient"
            && inv.TargetMethod.Name is "SendAsync" or "Send" or "GetAsync" or "PostAsync" or "PutAsync" or "DeleteAsync" or "PatchAsync";
    }

    internal static Dictionary<CaptureId, ILocalSymbol> CollectFlowCaptures(ControlFlowGraph cfg)
    {
        var captures = new Dictionary<CaptureId, ILocalSymbol>();
        foreach (BasicBlock block in cfg.Blocks)
        {
            foreach (IOperation op in block.Operations)
            {
                CollectCapturesFromOp(op, captures);
            }

            if (block.BranchValue is not null)
            {
                CollectCapturesFromOp(block.BranchValue, captures);
            }
        }

        return captures;
    }

    internal static ILocalSymbol? ExtractLocal(IOperation operation, Dictionary<CaptureId, ILocalSymbol> flowCaptures)
    {
        IOperation current = operation;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current switch
        {
            ILocalReferenceOperation localRef => localRef.Local,
            IFlowCaptureReferenceOperation capRef when flowCaptures.TryGetValue(capRef.Id, out ILocalSymbol? local) => local,
            _ => null,
        };
    }

    private static void CollectCapturesFromOp(IOperation op, Dictionary<CaptureId, ILocalSymbol> captures)
    {
        if (op is IFlowCaptureOperation capture)
        {
            IOperation value = capture.Value;
            while (value is IConversionOperation conv)
            {
                value = conv.Operand;
            }

            if (value is ILocalReferenceOperation localRef)
            {
                captures[capture.Id] = localRef.Local;
            }
        }

        foreach (IOperation child in op.ChildOperations)
        {
            CollectCapturesFromOp(child, captures);
        }
    }

    private static IOperation UnwrapAsync(IOperation op)
    {
        IOperation current = op;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
                continue;
            }

            if (current is IAwaitOperation awaitOp)
            {
                current = awaitOp.Operation;
                continue;
            }

            if (current is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } configured })
            {
                current = configured;
                continue;
            }

            return current;
        }
    }

    private static bool TryExtractNullCheckLocal(
        IOperation branchValue,
        Func<IOperation, ILocalSymbol?> extractLocal,
        out ILocalSymbol? checkedLocal,
        out bool isNotNullCheck)
    {
        checkedLocal = null;
        isNotNullCheck = false;
        bool negated = false;
        IOperation current = branchValue;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
                continue;
            }

            if (current is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                current = unary.Operand;
                continue;
            }

            break;
        }

        if (current is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } bin)
        {
            ILocalSymbol? local = IsNullLiteral(bin.RightOperand) ? extractLocal(bin.LeftOperand)
                : IsNullLiteral(bin.LeftOperand) ? extractLocal(bin.RightOperand)
                : null;
            if (local is not null)
            {
                checkedLocal = local;
                isNotNullCheck = (bin.OperatorKind == BinaryOperatorKind.NotEquals) ^ negated;
                return true;
            }
        }
        else if (current is IIsPatternOperation isPattern && extractLocal(isPattern.Value) is { } patLocal)
        {
            if (isPattern.Pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
            {
                checkedLocal = patLocal;
                isNotNullCheck = negated;
                return true;
            }

            if (isPattern.Pattern is INegatedPatternOperation { Pattern: IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } })
            {
                checkedLocal = patLocal;
                isNotNullCheck = !negated;
                return true;
            }
        }
        else if (current is IIsNullOperation isNull && extractLocal(isNull.Operand) is { } isNullLocal)
        {
            checkedLocal = isNullLocal;
            isNotNullCheck = negated;
            return true;
        }

        return false;
    }

    private static bool IsNullLiteral(IOperation op)
    {
        while (op is IConversionOperation conv)
        {
            op = conv.Operand;
        }

        return op.ConstantValue is { HasValue: true, Value: null };
    }

    private static bool TryExtractTryAddTransferredLocal(
        IOperation branchValue,
        Func<IOperation, ILocalSymbol?> extractLocal,
        out ILocalSymbol? transferredLocal,
        out bool negated)
    {
        negated = false;
        IOperation current = branchValue;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
                continue;
            }

            if (current is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } unary)
            {
                negated = !negated;
                current = unary.Operand;
                continue;
            }

            break;
        }

        if (current is IInvocationOperation { TargetMethod.Name: "TryAdd", Instance: IFieldReferenceOperation or IPropertyReferenceOperation } inv)
        {
            foreach (IArgumentOperation arg in inv.Arguments)
            {
                if (extractLocal(arg.Value) is { } local)
                {
                    transferredLocal = local;
                    return true;
                }
            }
        }

        transferredLocal = null;
        return false;
    }
}
