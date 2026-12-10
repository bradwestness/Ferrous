using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Ferrous.Pedantic.Checkers;

internal static class UnmanagedMemoryOperations
{
    public static bool TryGetAllocKind(IMethodSymbol method, out string? kind)
    {
        string? type = method.ContainingType?.ToDisplayString();
        if (type == "System.Runtime.InteropServices.NativeMemory"
            && method.Name is "Alloc" or "AllocZeroed" or "AlignedAlloc")
        {
            kind = "pointer";
            return true;
        }

        if (type == "System.Runtime.InteropServices.Marshal"
            && method.Name is "AllocHGlobal" or "AllocCoTaskMem")
        {
            kind = "pointer";
            return true;
        }

        if (type == "System.Runtime.InteropServices.GCHandle" && method.Name == "Alloc")
        {
            kind = "GCHandle";
            return true;
        }

        kind = null;
        return false;
    }

    public static bool TryExtractFreedLocal(IInvocationOperation inv, out ILocalSymbol? local)
    {
        string? type = inv.TargetMethod.ContainingType?.ToDisplayString();
        if (type == "System.Runtime.InteropServices.NativeMemory"
            && inv.TargetMethod.Name is "Free" or "AlignedFree"
            && inv.Arguments.Length >= 1
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation nativeLocal)
        {
            local = nativeLocal.Local;
            return true;
        }

        if (type == "System.Runtime.InteropServices.Marshal"
            && inv.TargetMethod.Name is "FreeHGlobal" or "FreeCoTaskMem"
            && inv.Arguments.Length >= 1
            && Unwrap(inv.Arguments[0].Value) is ILocalReferenceOperation marshalLocal)
        {
            local = marshalLocal.Local;
            return true;
        }

        if (type == "System.Runtime.InteropServices.GCHandle"
            && inv.TargetMethod.Name == "Free"
            && inv.Instance is not null
            && Unwrap(inv.Instance) is ILocalReferenceOperation gcLocal)
        {
            local = gcLocal.Local;
            return true;
        }

        local = null;
        return false;
    }

    public static bool IsOwnershipTransferCreation(IObjectCreationOperation creation)
        => creation.Type?.ToDisplayString() == "System.Buffers.MemoryHandle";

    public static IOperation Unwrap(IOperation op)
    {
        IOperation current = op;
        while (current is IConversionOperation conv)
        {
            current = conv.Operand;
        }

        return current;
    }
}
