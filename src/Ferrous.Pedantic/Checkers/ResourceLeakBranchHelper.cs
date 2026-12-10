using System.Collections.Generic;
using System.Collections.Immutable;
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
        ControlFlowGraph cfg,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures,
        Func<IOperation, ILocalSymbol?> extractLocal)
    {
        HashSet<ILocalSymbol> fallState = state;
        HashSet<ILocalSymbol> condState = state;

        if (block.BranchValue is not null)
        {
            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                && extractLocal(block.BranchValue) is { } retLocal)
            {
                state.Remove(retLocal);
            }
            else if (block.ConditionalSuccessor is not null)
            {
                if (TryExtractTryAddTransferredLocal(block.BranchValue, extractLocal, out ILocalSymbol? tryAddLocal, out bool negated)
                    && state.Contains(tryAddLocal!))
                {
                    var withoutTransferred = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
                    withoutTransferred.Remove(tryAddLocal!);
                    bool trueMeansCond = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) ^ negated;
                    (fallState, condState) = trueMeansCond ? (state, withoutTransferred) : (withoutTransferred, state);
                }
                else if (TryExtractNullCheckLocal(block.BranchValue, extractLocal, out ILocalSymbol? nullCheckedLocal, out bool isNotNullCheck)
                    && state.Contains(nullCheckedLocal!))
                {
                    var withoutNull = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
                    withoutNull.Remove(nullCheckedLocal!);
                    bool nullMeansCond = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) ^ isNotNullCheck;
                    (fallState, condState) = nullMeansCond ? (state, withoutNull) : (withoutNull, state);
                }
            }
        }

        fallState = ApplyFinallyDisposals(block.FallThroughSuccessor, fallState, cfg, flowCaptures);
        condState = ApplyFinallyDisposals(block.ConditionalSuccessor, condState, cfg, flowCaptures);
        return (fallState, condState);
    }

    private static HashSet<ILocalSymbol> ApplyFinallyDisposals(
        ControlFlowBranch? branch,
        HashSet<ILocalSymbol> state,
        ControlFlowGraph cfg,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures)
    {
        if (branch is not { FinallyRegions.Length: > 0 } || state.Count == 0)
        {
            return state;
        }

        HashSet<ILocalSymbol> disposed = CollectFinallyDisposedLocals(branch.FinallyRegions, cfg, flowCaptures);
        if (disposed.Count == 0)
        {
            return state;
        }

        var next = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
        next.ExceptWith(disposed);
        return next;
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

    internal static HashSet<ILocalSymbol> CollectExternalCollectionAliases(ControlFlowGraph cfg)
    {
        var aliases = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var nonAliases = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (BasicBlock block in cfg.Blocks)
        {
            foreach (IOperation op in block.Operations)
            {
                CollectAliasesFromOp(op, aliases, nonAliases);
            }
        }

        aliases.ExceptWith(nonAliases);
        return aliases;
    }

    internal static bool IsExternalCollectionTransfer(
        IInvocationOperation invocation,
        HashSet<ILocalSymbol> externalAliases)
    {
        if (invocation.Instance is null
            || invocation.TargetMethod.Name is not ("Add" or "AddOrUpdate" or "Enqueue" or "Push" or "Insert"))
        {
            return false;
        }

        IOperation recv = invocation.Instance;
        while (recv is IConversionOperation conv)
        {
            recv = conv.Operand;
        }

        return recv is IFieldReferenceOperation or IPropertyReferenceOperation or IParameterReferenceOperation
            || (recv is ILocalReferenceOperation localRef && externalAliases.Contains(localRef.Local));
    }

    internal static HashSet<ILocalSymbol> CollectFinallyDisposedLocals(
        ImmutableArray<ControlFlowRegion> finallyRegions,
        ControlFlowGraph cfg,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures)
    {
        var disposed = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (ControlFlowRegion region in finallyRegions)
        {
            for (int b = region.FirstBlockOrdinal; b <= region.LastBlockOrdinal && b < cfg.Blocks.Length; b++)
            {
                foreach (IOperation op in cfg.Blocks[b].Operations)
                {
                    CollectDisposedInOp(op, disposed, flowCaptures);
                }
            }
        }

        return disposed;
    }

    private static void CollectAliasesFromOp(
        IOperation op,
        HashSet<ILocalSymbol> aliases,
        HashSet<ILocalSymbol> nonAliases)
    {
        if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assign)
        {
            IOperation value = assign.Value;
            while (value is IConversionOperation conv)
            {
                value = conv.Operand;
            }

            if (value is IFieldReferenceOperation or IPropertyReferenceOperation or IParameterReferenceOperation)
            {
                aliases.Add(targetLocal.Local);
            }
            else
            {
                nonAliases.Add(targetLocal.Local);
            }
        }

        foreach (IOperation child in op.ChildOperations)
        {
            CollectAliasesFromOp(child, aliases, nonAliases);
        }
    }

    private static void CollectDisposedInOp(
        IOperation op,
        HashSet<ILocalSymbol> disposed,
        Dictionary<CaptureId, ILocalSymbol> flowCaptures)
    {
        if (op is IInvocationOperation { Instance: { } instance, TargetMethod.Name: "Dispose" or "DisposeAsync" or "Close" }
            && ExtractLocal(instance, flowCaptures) is { } local)
        {
            disposed.Add(local);
        }

        foreach (IOperation child in op.ChildOperations)
        {
            CollectDisposedInOp(child, disposed, flowCaptures);
        }
    }
}
