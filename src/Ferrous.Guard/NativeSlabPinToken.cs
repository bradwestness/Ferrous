using System.Buffers;

namespace Ferrous.Guard;

/// <summary>
/// Per-pin <see cref="IPinnable"/> token pooled on each <see cref="NativeSlabPool"/> slot via an
/// intrusive freelist. Guarding unpinning with <see cref="IsActive"/> prevents copied
/// <see cref="MemoryHandle"/> double-disposals or direct <see cref="MemoryManager{T}.Unpin"/>
/// calls from stealing another active pin's reference count.
/// </summary>
internal sealed class NativeSlabPinToken : IPinnable
{
    private readonly NativeSlabPool _pool;
    private readonly int _slotIndex;

    internal NativeSlabPinToken(NativeSlabPool pool, int slotIndex)
    {
        _pool = pool;
        _slotIndex = slotIndex;
    }

    internal bool IsActive { get; set; }

    internal NativeSlabPinToken? NextFree { get; set; }

    public MemoryHandle Pin(int elementIndex = 0)
    {
        throw new NotSupportedException("Pinning directly on a NativeSlabPinToken is not supported.");
    }

    public void Unpin()
    {
        _pool.UnpinToken(_slotIndex, this);
    }
}
