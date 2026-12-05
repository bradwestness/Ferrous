using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Recognizes safe or explicitly intentional numeric cast patterns for <c>FE0415</c>:
/// <list type="bullet">
///   <item><description>Explicit <c>unchecked(...)</c> expressions and <c>unchecked { }</c> blocks.</description></item>
///   <item><description>Unsigned range/bounds-check idioms (<c>(uint)i &lt; (uint)len</c>).</description></item>
///   <item><description>Direct arguments to <c>System.Numerics.BitOperations.*</c>.</description></item>
///   <item><description>Integral operands provably within the target type's range via <c>Math.Min</c>/<c>Max</c>/<c>Clamp</c>, <c>%</c>, or <c>&amp;</c>.</description></item>
/// </list>
/// </summary>
internal static class LossyCastHelper
{
    public static bool IsSafeOrIntentionalCast(
        IConversionOperation conv,
        SpecialType source,
        SpecialType target)
    {
        if (IsInsideExplicitUncheckedContext(conv.Syntax))
        {
            return true;
        }

        if (IsUnsignedBoundsCheckIdiom(conv, source, target))
        {
            return true;
        }

        if (IsBitOperationsArgument(conv))
        {
            return true;
        }

        if (TryGetTargetRange(source, out _, out _)
            && TryGetTargetRange(target, out decimal targetMin, out decimal targetMax)
            && TryComputeIntegralInterval(conv.Operand, depth: 0, out decimal min, out decimal max)
            && min >= targetMin
            && max <= targetMax)
        {
            return true;
        }

        return false;
    }

    private static bool IsInsideExplicitUncheckedContext(SyntaxNode syntax)
    {
        for (SyntaxNode? cur = syntax.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is CheckedExpressionSyntax checkedExpr)
            {
                return checkedExpr.IsKind(SyntaxKind.UncheckedExpression);
            }

            if (cur is CheckedStatementSyntax checkedStmt)
            {
                return checkedStmt.IsKind(SyntaxKind.UncheckedStatement);
            }

            if (cur is MemberDeclarationSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
            {
                break;
            }
        }

        return false;
    }

    private static bool IsUnsignedBoundsCheckIdiom(
        IConversionOperation conv,
        SpecialType source,
        SpecialType target)
    {
        bool isSignedToSameWidthUnsigned = (source == SpecialType.System_Int32 && target == SpecialType.System_UInt32)
            || (source == SpecialType.System_Int64 && target == SpecialType.System_UInt64);
        if (!isSignedToSameWidthUnsigned)
        {
            return false;
        }

        if (conv.Parent is not IBinaryOperation binary
            || binary.OperatorKind is not (BinaryOperatorKind.LessThan
                or BinaryOperatorKind.LessThanOrEqual
                or BinaryOperatorKind.GreaterThan
                or BinaryOperatorKind.GreaterThanOrEqual))
        {
            return false;
        }

        IOperation other = binary.LeftOperand == conv ? binary.RightOperand : binary.LeftOperand;
        if (other is IConversionOperation { IsImplicit: false } otherConv
            && otherConv.Type?.SpecialType == target)
        {
            return true;
        }

        return other.ConstantValue.HasValue && other.Type?.SpecialType == target;
    }

    private static bool IsBitOperationsArgument(IConversionOperation conv)
    {
        return conv.Parent is IArgumentOperation arg
            && arg.Parent is IInvocationOperation inv
            && inv.TargetMethod.ContainingType?.ToDisplayString() == "System.Numerics.BitOperations";
    }

    private static bool TryComputeIntegralInterval(
        IOperation op,
        int depth,
        out decimal min,
        out decimal max)
    {
        if (depth > 8 || op.Type is null || !TryGetTargetRange(op.Type.SpecialType, out _, out _))
        {
            min = 0;
            max = 0;
            return false;
        }

        if (op.ConstantValue is { HasValue: true, Value: not null } cv
            && TryToDecimal(cv.Value, out decimal constantVal))
        {
            min = constantVal;
            max = constantVal;
            return true;
        }

        switch (op)
        {
            case IParenthesizedOperation paren:
                return TryComputeIntegralInterval(paren.Operand, depth + 1, out min, out max);

            case IConversionOperation conv when conv.IsImplicit && conv.Operand.Type is not null
                && TryGetTargetRange(conv.Operand.Type.SpecialType, out _, out _):
                return TryComputeIntegralInterval(conv.Operand, depth + 1, out min, out max);

            case IInvocationOperation inv:
                if (TryComputeMathInvocationInterval(inv, depth, out min, out max))
                {
                    return true;
                }

                break;

            case IBinaryOperation binary:
                if (TryComputeBinaryInterval(binary, depth, out min, out max))
                {
                    return true;
                }

                break;
        }

        if (op.Type is not null && TryGetTargetRange(op.Type.SpecialType, out min, out max))
        {
            return true;
        }

        min = 0;
        max = 0;
        return false;
    }

    private static bool TryComputeMathInvocationInterval(
        IInvocationOperation inv,
        int depth,
        out decimal min,
        out decimal max)
    {
        min = 0;
        max = 0;

        IMethodSymbol method = inv.TargetMethod;
        string? containingType = method.ContainingType?.ToDisplayString();
        bool isMathOrNumeric = containingType is "System.Math"
            || (method.ContainingType?.SpecialType is SpecialType.System_Byte
                or SpecialType.System_SByte
                or SpecialType.System_Int16
                or SpecialType.System_UInt16
                or SpecialType.System_Int32
                or SpecialType.System_UInt32
                or SpecialType.System_Int64
                or SpecialType.System_UInt64);

        if (!isMathOrNumeric)
        {
            return false;
        }

        if (method.Name == "Min" && inv.Arguments.Length == 2
            && TryComputeIntegralInterval(inv.Arguments[0].Value, depth + 1, out decimal aMin, out decimal aMax)
            && TryComputeIntegralInterval(inv.Arguments[1].Value, depth + 1, out decimal bMin, out decimal bMax))
        {
            min = Math.Min(aMin, bMin);
            max = Math.Min(aMax, bMax);
            return true;
        }

        if (method.Name == "Max" && inv.Arguments.Length == 2
            && TryComputeIntegralInterval(inv.Arguments[0].Value, depth + 1, out decimal cMin, out decimal cMax)
            && TryComputeIntegralInterval(inv.Arguments[1].Value, depth + 1, out decimal dMin, out decimal dMax))
        {
            min = Math.Max(cMin, dMin);
            max = Math.Max(cMax, dMax);
            return true;
        }

        if (method.Name == "Clamp" && inv.Arguments.Length == 3
            && TryComputeIntegralInterval(inv.Arguments[1].Value, depth + 1, out decimal loMin, out _)
            && TryComputeIntegralInterval(inv.Arguments[2].Value, depth + 1, out _, out decimal hiMax)
            && loMin <= hiMax)
        {
            min = loMin;
            max = hiMax;
            return true;
        }

        return false;
    }

    private static bool TryComputeBinaryInterval(
        IBinaryOperation binary,
        int depth,
        out decimal min,
        out decimal max)
    {
        min = 0;
        max = 0;

        if (binary.OperatorKind == BinaryOperatorKind.And)
        {
            if (TryGetNonNegativeConstant(binary.RightOperand, out decimal rMask))
            {
                min = 0;
                max = rMask;
                return true;
            }

            if (TryGetNonNegativeConstant(binary.LeftOperand, out decimal lMask))
            {
                min = 0;
                max = lMask;
                return true;
            }

            return false;
        }

        if (binary.OperatorKind == BinaryOperatorKind.Remainder
            && TryGetNonZeroConstant(binary.RightOperand, out decimal divisor))
        {
            decimal absDiv = Math.Abs(divisor);
            if (TryComputeIntegralInterval(binary.LeftOperand, depth + 1, out decimal lMin, out _))
            {
                min = lMin >= 0 ? 0 : -(absDiv - 1);
            }
            else
            {
                min = -(absDiv - 1);
            }

            max = absDiv - 1;
            return true;
        }

        if (binary.OperatorKind == BinaryOperatorKind.Add
            && binary.Type is not null
            && TryGetTargetRange(binary.Type.SpecialType, out decimal addTypeMin, out decimal addTypeMax)
            && TryComputeIntegralInterval(binary.LeftOperand, depth + 1, out decimal aMin, out decimal aMax)
            && TryComputeIntegralInterval(binary.RightOperand, depth + 1, out decimal bMin, out decimal bMax))
        {
            decimal lo = aMin + bMin;
            decimal hi = aMax + bMax;
            if (lo >= addTypeMin && hi <= addTypeMax)
            {
                min = lo;
                max = hi;
            }
            else
            {
                min = addTypeMin;
                max = addTypeMax;
            }

            return true;
        }

        if (binary.OperatorKind == BinaryOperatorKind.Subtract
            && binary.Type is not null
            && TryGetTargetRange(binary.Type.SpecialType, out decimal subTypeMin, out decimal subTypeMax)
            && TryComputeIntegralInterval(binary.LeftOperand, depth + 1, out decimal sMin, out decimal sMax)
            && TryComputeIntegralInterval(binary.RightOperand, depth + 1, out decimal tMin, out decimal tMax))
        {
            decimal lo = sMin - tMax;
            decimal hi = sMax - tMin;
            if (lo >= subTypeMin && hi <= subTypeMax)
            {
                min = lo;
                max = hi;
            }
            else
            {
                min = subTypeMin;
                max = subTypeMax;
            }

            return true;
        }

        return false;
    }

    private static bool TryGetNonNegativeConstant(IOperation op, out decimal value)
    {
        if (op.ConstantValue is { HasValue: true, Value: not null } cv
            && TryToDecimal(cv.Value, out value)
            && value >= 0)
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetNonZeroConstant(IOperation op, out decimal value)
    {
        if (op.ConstantValue is { HasValue: true, Value: not null } cv
            && TryToDecimal(cv.Value, out value)
            && value != 0)
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryToDecimal(object raw, out decimal value)
    {
        decimal? converted = raw switch
        {
            sbyte v => v,
            byte v => v,
            short v => v,
            ushort v => v,
            int v => v,
            uint v => v,
            long v => v,
            ulong v => v,
            _ => null,
        };

        if (converted.HasValue)
        {
            value = converted.Value;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetTargetRange(SpecialType type, out decimal min, out decimal max)
    {
        switch (type)
        {
            case SpecialType.System_SByte:
                min = sbyte.MinValue;
                max = sbyte.MaxValue;
                return true;
            case SpecialType.System_Byte:
                min = byte.MinValue;
                max = byte.MaxValue;
                return true;
            case SpecialType.System_Int16:
                min = short.MinValue;
                max = short.MaxValue;
                return true;
            case SpecialType.System_UInt16:
                min = ushort.MinValue;
                max = ushort.MaxValue;
                return true;
            case SpecialType.System_Int32:
                min = int.MinValue;
                max = int.MaxValue;
                return true;
            case SpecialType.System_UInt32:
                min = uint.MinValue;
                max = uint.MaxValue;
                return true;
            case SpecialType.System_Int64:
                min = long.MinValue;
                max = long.MaxValue;
                return true;
            case SpecialType.System_UInt64:
                min = ulong.MinValue;
                max = ulong.MaxValue;
                return true;
            default:
                min = 0;
                max = 0;
                return false;
        }
    }
}
