using System.Buffers;

namespace Ferrous.Guard;

/// <summary>
/// Per-slot pooled <see cref="MemoryManager{T}"/> backed directly by off-heap memory owned by a
/// <see cref="NativeSlabPool"/>. Because the underlying slab is allocated with
/// <see cref="System.Runtime.InteropServices.NativeMemory.AlignedAlloc(nuint, nuint)"/>,
/// <see cref="Pin"/> never creates a GC <see cref="System.Runtime.InteropServices.GCHandle"/>.
/// </summary>
internal sealed class NativeSlabMemoryManager : MemoryManager<byte>
{
    private readonly NativeSlabPool _pool;
    private readonly int _slotIndex;

    internal NativeSlabMemoryManager(NativeSlabPool pool, int slotIndex)
    {
        _pool = pool;
        _slotIndex = slotIndex;
    }

    public override Memory<byte> Memory
    {
        get
        {
            _pool.EnsureSlotLiveForMemory(_slotIndex);
            return CreateMemory(_pool.BlockSize);
        }
    }

    internal Memory<byte> CreateBlockMemory() => CreateMemory(_pool.BlockSize);

    public override Span<byte> GetSpan()
    {
        return _pool.GetSlotSpanForMemory(_slotIndex);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        return _pool.PinSlot(_slotIndex, elementIndex);
    }

    public override void Unpin()
    {
        // Intentional no-op: each MemoryHandle returned by Pin() carries its own per-pin
        // NativeSlabPinToken so direct MemoryManager<byte>.Unpin() calls cannot steal active pin counts.
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pool.ReturnMemoryOwner(_slotIndex);
        }
    }
}
