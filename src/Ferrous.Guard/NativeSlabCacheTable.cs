using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Guard;

/// <summary>
/// Manages the slot metadata array, freelist stack, hash index, and CLOCK eviction hand
/// for <see cref="NativeSlabCache{TKey}"/>. All methods require the owning cache's lock to be held.
/// </summary>
internal struct NativeSlabCacheTable<TKey>
    where TKey : notnull
{
    private readonly NativeSlabCacheSlot<TKey>[] _slots;
    private readonly NativeSlabKeyIndex<TKey> _index;
    private readonly int[] _freeStack;
    private int _freeCount;
    private int _clockHand;

    public NativeSlabCacheTable(int blockCount)
    {
        _slots = new NativeSlabCacheSlot<TKey>[blockCount];
        _freeStack = new int[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            _slots[i].Generation = 1;
            _freeStack[i] = blockCount - 1 - i;
        }

        _freeCount = blockCount;
        _index = new NativeSlabKeyIndex<TKey>(blockCount);
    }

    public int ResidentCount { get; private set; }

    public readonly ref NativeSlabCacheSlot<TKey> GetSlot(int slotIndex) => ref _slots[slotIndex];

    public readonly int Find(TKey key, int hash, IEqualityComparer<TKey> comparer)
    {
        return _index.Find(_slots, key, hash, comparer);
    }

    public readonly int GetSlotIndex(int tablePos) => _index.GetSlotIndex(tablePos);

    public readonly bool IsPinValid(bool isBufferLive, int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        return isBufferLive
            && slotIndex >= 0
            && slotIndex < _slots.Length
            && _slots[slotIndex].IsPinValid(generation, pinMask, overflowToken);
    }

    public bool TryAcquireWritableSlot(
        out int slotIdx,
        out bool evicted,
        [MaybeNull] out TKey evictedKey)
    {
        evicted = false;
        evictedKey = default;

        if (_freeCount > 0)
        {
            _freeCount--;
            slotIdx = _freeStack[_freeCount];
            return true;
        }

        // CLOCK eviction over unpinned resident slots (at most 2 full sweeps)
        int blockCount = _slots.Length;
        int maxScans = blockCount * 2;
        for (int scanned = 0; scanned < maxScans; scanned++)
        {
            int candidate = _clockHand;
            _clockHand = candidate + 1 == blockCount ? 0 : candidate + 1;

            ref NativeSlabCacheSlot<TKey> slot = ref _slots[candidate];
            if (slot.State != NativeSlabCacheSlot<TKey>.StateResident || slot.PinCount > 0)
            {
                continue;
            }

            if (slot.Referenced)
            {
                slot.Referenced = false;
                continue;
            }

            // Found unpinned, unreferenced victim — locate by slot identity (safe even for non-reflexive keys like NaN)
            int tablePos = _index.FindSlot(candidate, slot.HashCode);
            if (tablePos >= 0)
            {
                _index.Remove(_slots, tablePos);
            }

            evicted = true;
            evictedKey = slot.Key;
            ResidentCount--;
            slot.ResetToEmptyWithNextGeneration();
            slotIdx = candidate;
            return true;
        }

        slotIdx = -1;
        return false;
    }

    public void DetachExistingSlotByIdentity(int existingSlot, int hash)
    {
        // Re-locate existingSlot by slot identity: CLOCK eviction may have backward-shifted
        // _index and moved existingSlot to an earlier probe position.
        int currentPos = _index.FindSlot(existingSlot, hash);
        if (currentPos >= 0)
        {
            _index.Remove(_slots, currentPos);
        }

        _slots[existingSlot].State = NativeSlabCacheSlot<TKey>.StateDetached;
        ResidentCount--;
    }

    public void PopulateResident(int slotIdx, TKey key, int hash, int payloadLength)
    {
        _slots[slotIdx].PopulateResident(key, hash, payloadLength);
        _index.Insert(slotIdx, hash);
        ResidentCount++;
    }

    public void RemoveAt(int tablePos, bool isDisposed)
    {
        int slotIdx = _index.GetSlotIndex(tablePos);
        _index.Remove(_slots, tablePos);
        ResidentCount--;
        DetachOrReclaim(slotIdx, isDisposed);
    }

    public void ClearResident(bool isDisposed)
    {
        if (ResidentCount == 0)
        {
            return;
        }

        _index.Clear();
        ResidentCount = 0;

        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == NativeSlabCacheSlot<TKey>.StateResident)
            {
                DetachOrReclaim(i, isDisposed);
            }
        }
    }

    public void MarkAllDisposed()
    {
        _index.Clear();
        ResidentCount = 0;
        _freeCount = 0;

        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == NativeSlabCacheSlot<TKey>.StateResident)
            {
                _slots[i].State = _slots[i].PinCount > 0
                    ? NativeSlabCacheSlot<TKey>.StateDetached
                    : NativeSlabCacheSlot<TKey>.StateEmpty;
            }
        }
    }

    public void ReclaimUnpinned(int slotIdx, bool isDisposed)
    {
        _slots[slotIdx].ResetToEmptyWithNextGeneration();
        if (!isDisposed)
        {
            _freeStack[_freeCount] = slotIdx;
            _freeCount++;
        }
    }

    public readonly void BumpAllGenerations()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i].Generation = checked(_slots[i].Generation + 1);
        }
    }

    private void DetachOrReclaim(int slotIdx, bool isDisposed)
    {
        if (_slots[slotIdx].PinCount > 0)
        {
            _slots[slotIdx].State = NativeSlabCacheSlot<TKey>.StateDetached;
        }
        else
        {
            ReclaimUnpinned(slotIdx, isDisposed);
        }
    }
}
