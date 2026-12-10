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

        if (block.ConditionalSuccessor is not null
            && TryExtractTryAddTransferredLocal(block.BranchValue, extractLocal, out ILocalSymbol? tryAddLocal, out bool negated)
            && state.Contains(tryAddLocal!))
        {
            var withoutTransferred = new HashSet<ILocalSymbol>(state, SymbolEqualityComparer.Default);
            withoutTransferred.Remove(tryAddLocal!);
            bool trueMeansCond = (block.ConditionKind == ControlFlowConditionKind.WhenTrue) ^ negated;
            return trueMeansCond ? (state, withoutTransferred) : (withoutTransferred, state);
        }

        return (state, state);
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
