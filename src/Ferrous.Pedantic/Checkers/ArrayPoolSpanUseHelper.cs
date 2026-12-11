using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

/// <summary>
/// Helpers classifying whether a 0-argument <c>AsSpan()</c>/<c>AsMemory()</c> view of a rented
/// <see cref="System.Buffers.ArrayPool{T}"/> buffer is safe (immediately sliced, write-only reset,
/// or passed solely to <c>MemoryMarshal.GetReference</c>).
/// </summary>
internal static class ArrayPoolSpanUseHelper
{
    internal static bool IsImmediatelySliced(IInvocationOperation inv)
    {
        IOperation? parent = UnwrapParent(inv);
        if (parent is IInvocationOperation { TargetMethod.Name: "Slice" })
        {
            return true;
        }

        if (parent is IPropertyReferenceOperation { Arguments.Length: 1 } propRef
            && propRef.Arguments[0].Value.Type?.Name == "Range")
        {
            return true;
        }

        return inv.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax;
    }

    internal static bool IsWriteOnlyReset(IInvocationOperation inv)
    {
        IOperation? parent = UnwrapParent(inv);
        if (parent is IPropertyReferenceOperation { Property.Name: "Span" } spanProp)
        {
            parent = UnwrapParent(spanProp);
        }

        return parent is IInvocationOperation { TargetMethod.Name: "Clear" or "Fill", Instance: not null };
    }

    internal static bool IsMemoryMarshalGetReferenceOnly(IInvocationOperation inv, ControlFlowGraph cfg)
    {
        if (IsMemoryMarshalGetReferenceArg(inv))
        {
            return true;
        }

        IOperation? parent = UnwrapParent(inv);
        ILocalSymbol? spanLocal = parent switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation decl } => decl.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } => target.Local,
            _ => null,
        };

        if (spanLocal is null)
        {
            return false;
        }

        bool sawRead = false;
        foreach (BasicBlock block in cfg.Blocks)
        {
            foreach (IOperation root in EnumerateBlockRoots(block))
            {
                foreach (IOperation op in root.DescendantsAndSelf())
                {
                    if (op is ILocalReferenceOperation localRef
                        && SymbolEqualityComparer.Default.Equals(localRef.Local, spanLocal))
                    {
                        if (localRef.Parent is ISimpleAssignmentOperation assign && ReferenceEquals(assign.Target, localRef))
                        {
                            continue;
                        }

                        if (!IsMemoryMarshalGetReferenceArg(localRef))
                        {
                            return false;
                        }

                        sawRead = true;
                    }
                }
            }
        }

        return sawRead;
    }

    private static IOperation? UnwrapParent(IOperation op)
    {
        IOperation? parent = op.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent;
    }

    private static IEnumerable<IOperation> EnumerateBlockRoots(BasicBlock block)
    {
        foreach (IOperation op in block.Operations)
        {
            yield return op;
        }

        if (block.BranchValue is not null)
        {
            yield return block.BranchValue;
        }
    }

    private static bool IsMemoryMarshalGetReferenceArg(IOperation op)
    {
        IOperation? parent = UnwrapParent(op);
        return parent is IArgumentOperation { Parent: IInvocationOperation call }
            && call.TargetMethod.Name == "GetReference"
            && call.TargetMethod.ContainingType?.ToDisplayString() == "System.Runtime.InteropServices.MemoryMarshal";
    }
}
