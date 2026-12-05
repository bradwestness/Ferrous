using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Collects enum constant values eliminated by dominating early-exit <c>if</c> guards
/// immediately preceding a <c>switch</c> statement or expression in the same block.
/// </summary>
internal static class DominatingEnumGuardCollector
{
    public static void CollectEliminatedValues(IOperation switchOp, IOperation switchedValue, HashSet<object> covered)
    {
        string? targetKey = GetValueKey(switchedValue);
        if (targetKey is null)
        {
            return;
        }

        // Walk up to find the statement directly inside an IBlockOperation.
        // Bail out if the switch is nested inside a loop within the block.
        IOperation statement = switchOp;
        while (statement.Parent is not null && statement.Parent is not IBlockOperation)
        {
            if (statement.Parent is ILoopOperation)
            {
                return;
            }

            statement = statement.Parent;
        }

        if (statement.Parent is not IBlockOperation block)
        {
            return;
        }

        var eliminated = new HashSet<object>();
        foreach (IOperation sibling in block.Operations)
        {
            if (sibling == statement)
            {
                break;
            }

            if (sibling is IConditionalOperation { WhenFalse: null } cond
                && AlwaysExits(cond.WhenTrue))
            {
                CollectEqualEnumConstants(cond.Condition, targetKey, eliminated);
            }
            else if (MutatesTargetOrPrefix(sibling, targetKey))
            {
                eliminated.Clear();
            }
        }

        foreach (object val in eliminated)
        {
            covered.Add(val);
        }
    }

    private static bool MutatesTargetOrPrefix(IOperation op, string targetKey)
    {
        foreach (IOperation desc in op.DescendantsAndSelf())
        {
            switch (desc)
            {
                case IAssignmentOperation assign when MatchesTargetOrPrefix(assign.Target, targetKey):
                case IIncrementOrDecrementOperation inc when MatchesTargetOrPrefix(inc.Target, targetKey):
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } arg
                    when MatchesTargetOrPrefix(arg.Value, targetKey):
                    return true;
            }
        }

        return false;
    }

    private static bool MatchesTargetOrPrefix(IOperation candidate, string targetKey)
    {
        string? candidateKey = GetValueKey(candidate);
        if (candidateKey is null)
        {
            return false;
        }

        return candidateKey == targetKey
            || (targetKey.Length > candidateKey.Length
                && targetKey.StartsWith(candidateKey, StringComparison.Ordinal)
                && targetKey[candidateKey.Length] == '.');
    }

    private static bool AlwaysExits(IOperation branch)
    {
        switch (branch)
        {
            case IReturnOperation or IThrowOperation or IBranchOperation:
                return true;
            case IBlockOperation block when block.Operations.Length > 0:
                return AlwaysExits(block.Operations[block.Operations.Length - 1]);
            default:
                return false;
        }
    }

    private static void CollectEqualEnumConstants(IOperation condition, string targetKey, HashSet<object> covered)
    {
        switch (condition)
        {
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } orOp:
                CollectEqualEnumConstants(orOp.LeftOperand, targetKey, covered);
                CollectEqualEnumConstants(orOp.RightOperand, targetKey, covered);
                break;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } eqOp:
                TryCollectEquality(eqOp.LeftOperand, eqOp.RightOperand, targetKey, covered);
                TryCollectEquality(eqOp.RightOperand, eqOp.LeftOperand, targetKey, covered);
                break;

            case IIsPatternOperation isPat when GetValueKey(isPat.Value) == targetKey:
                CollectPatternConstants(isPat.Pattern, covered);
                break;
        }
    }

    private static void TryCollectEquality(
        IOperation candidateTarget,
        IOperation candidateConst,
        string targetKey,
        HashSet<object> covered)
    {
        if (GetValueKey(candidateTarget) == targetKey
            && Unwrap(candidateConst).ConstantValue is { HasValue: true, Value: not null } cv)
        {
            covered.Add(cv.Value);
        }
    }

    private static void CollectPatternConstants(IPatternOperation pattern, HashSet<object> covered)
    {
        switch (pattern)
        {
            case IConstantPatternOperation constant when constant.Value.ConstantValue is { HasValue: true, Value: not null }:
                covered.Add(constant.Value.ConstantValue.Value);
                break;
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } orPattern:
                CollectPatternConstants(orPattern.LeftPattern, covered);
                CollectPatternConstants(orPattern.RightPattern, covered);
                break;
        }
    }

    private static string? GetValueKey(IOperation op)
    {
        IOperation unwrapped = Unwrap(op);
        return unwrapped switch
        {
            ILocalReferenceOperation local => $"L:{local.Local.Name}",
            IParameterReferenceOperation param => $"P:{param.Parameter.Name}",
            IFieldReferenceOperation field => field.Instance is not null
                ? (GetValueKey(field.Instance) is { } fInst ? $"{fInst}.F:{field.Field.Name}" : null)
                : $"SF:{field.Field.ContainingType?.Name}.{field.Field.Name}",
            IPropertyReferenceOperation prop => prop.Instance is not null
                ? (GetValueKey(prop.Instance) is { } pInst ? $"{pInst}.Pr:{prop.Property.Name}" : null)
                : $"SPr:{prop.Property.ContainingType?.Name}.{prop.Property.Name}",
            IInstanceReferenceOperation => "this",
            _ => null,
        };
    }

    private static IOperation Unwrap(IOperation op)
    {
        IOperation cur = op;
        while (cur is IConversionOperation conv)
        {
            cur = conv.Operand;
        }

        return cur;
    }
}
