using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Guard;

/// <summary>
/// Manages per-slot freelist, monotonic generations, lease/memory-owner flags, pooled
/// <see cref="NativeSlabMemoryManager"/> instances, and per-pin token freelists for <see cref="NativeSlabPool"/>.
/// All methods require the owning pool's lock to be held.
/// </summary>
internal struct NativeSlabPoolSlots
{
    private readonly int[] _freeStack;
    private readonly ulong[] _generations;
    private readonly bool[] _inUse;
    private readonly bool[] _ownedByMemoryOwner;
    private readonly int[] _pinCounts;
    private readonly NativeSlabMemoryManager?[] _managers;
    private readonly NativeSlabPinToken?[] _pinTokenHeads;

    public NativeSlabPoolSlots(int blockCount)
    {
        _freeStack = new int[blockCount];
        _generations = new ulong[blockCount];
        _inUse = new bool[blockCount];
        _ownedByMemoryOwner = new bool[blockCount];
        _pinCounts = new int[blockCount];
        _managers = new NativeSlabMemoryManager?[blockCount];
        _pinTokenHeads = new NativeSlabPinToken?[blockCount];

        for (int i = 0; i < blockCount; i++)
        {
            _freeStack[i] = blockCount - 1 - i;
            _generations[i] = 1;
        }

        FreeCount = blockCount;
    }

    public int FreeCount { get; private set; }

    public int ActiveLeaseCount { get; private set; }

    public int TotalPinCount { get; private set; }

    public readonly bool HasActiveReferences => ActiveLeaseCount > 0 || TotalPinCount > 0;

    public readonly bool IsSlotLive(bool isBufferLive, int slotIndex)
    {
        return isBufferLive
            && slotIndex >= 0
            && slotIndex < _inUse.Length
            && _inUse[slotIndex];
    }

    public readonly bool IsLeaseLive(bool isBufferLive, int slotIndex, ulong generation)
    {
        return IsSlotLive(isBufferLive, slotIndex)
            && _generations[slotIndex] == generation;
    }

    public bool TryRentLeaseSlot(bool clearBlock, out int slotIndex, out ulong generation)
    {
        if (FreeCount == 0)
        {
            slotIndex = -1;
            generation = 0;
            return false;
        }

        FreeCount--;
        slotIndex = _freeStack[FreeCount];
        _inUse[slotIndex] = !clearBlock;
        _ownedByMemoryOwner[slotIndex] = false;
        generation = _generations[slotIndex];
        ActiveLeaseCount++;
        return true;
    }

    public bool TryRentMemorySlot(
        NativeSlabPool pool,
        bool clearBlock,
        out int slotIndex,
        [NotNullWhen(true)] out NativeSlabMemoryManager? manager)
    {
        if (FreeCount == 0)
        {
            slotIndex = -1;
            manager = null;
            return false;
        }

        slotIndex = _freeStack[FreeCount - 1];
        manager = _managers[slotIndex] ??= new NativeSlabMemoryManager(pool, slotIndex);
        FreeCount--;
        _inUse[slotIndex] = !clearBlock;
        _ownedByMemoryOwner[slotIndex] = !clearBlock;
        ActiveLeaseCount++;
        return true;
    }

    public readonly void MarkClearedSlotLive(int slotIndex, bool ownedByMemoryOwner)
    {
        _inUse[slotIndex] = true;
        if (ownedByMemoryOwner)
        {
            _ownedByMemoryOwner[slotIndex] = true;
        }
    }

    public readonly NativeSlabMemoryManager GetOrCreateManager(NativeSlabPool pool, int slotIndex)
    {
        return _managers[slotIndex] ??= new NativeSlabMemoryManager(pool, slotIndex);
    }

    public NativeSlabPinToken AcquirePinToken(NativeSlabPool pool, int slotIndex)
    {
        if (_pinCounts[slotIndex] == int.MaxValue || TotalPinCount == int.MaxValue)
        {
            throw new InvalidOperationException("Maximum concurrent pin count reached for this NativeSlabPool.");
        }

        NativeSlabPinToken token;
        NativeSlabPinToken? head = _pinTokenHeads[slotIndex];
        if (head is not null)
        {
            _pinTokenHeads[slotIndex] = head.NextFree;
            head.NextFree = null;
            head.IsActive = true;
            token = head;
        }
        else
        {
            token = new NativeSlabPinToken(pool, slotIndex) { IsActive = true };
        }

        _pinCounts[slotIndex]++;
        TotalPinCount++;
        return token;
    }

    public bool TryUnpinToken(int slotIndex, NativeSlabPinToken token, out bool readyToRecycle)
    {
        readyToRecycle = false;
        if (slotIndex < 0 || slotIndex >= _pinCounts.Length || !token.IsActive || _pinCounts[slotIndex] == 0)
        {
            return false;
        }

        token.IsActive = false;
        token.NextFree = _pinTokenHeads[slotIndex];
        _pinTokenHeads[slotIndex] = token;

        _pinCounts[slotIndex]--;
        TotalPinCount--;
        readyToRecycle = _pinCounts[slotIndex] == 0 && !_inUse[slotIndex];
        return true;
    }

    public bool TryReleaseLease(int slotIndex, ulong generation, out bool readyToRecycle)
    {
        readyToRecycle = false;
        if (slotIndex < 0
            || slotIndex >= _inUse.Length
            || !_inUse[slotIndex]
            || _ownedByMemoryOwner[slotIndex]
            || _generations[slotIndex] != generation)
        {
            return false;
        }

        readyToRecycle = ReleaseSlotCore(slotIndex);
        return true;
    }

    public bool TryReleaseMemoryOwner(int slotIndex, out bool readyToRecycle)
    {
        readyToRecycle = false;
        if (slotIndex < 0
            || slotIndex >= _inUse.Length
            || !_inUse[slotIndex]
            || !_ownedByMemoryOwner[slotIndex])
        {
            return false;
        }

        readyToRecycle = ReleaseSlotCore(slotIndex);
        return true;
    }

    public void ReturnToFreeList(int slotIndex)
    {
        _freeStack[FreeCount] = slotIndex;
        FreeCount++;
    }

    public void ClearFreeList()
    {
        FreeCount = 0;
    }

    public readonly void BumpAllGenerations()
    {
        for (int i = 0; i < _generations.Length; i++)
        {
            _generations[i] = checked(_generations[i] + 1);
        }
    }

    private bool ReleaseSlotCore(int slotIndex)
    {
        _inUse[slotIndex] = false;
        _ownedByMemoryOwner[slotIndex] = false;
        _generations[slotIndex] = checked(_generations[slotIndex] + 1);
        ActiveLeaseCount--;
        return _pinCounts[slotIndex] == 0;
    }
}
