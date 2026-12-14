using System.Numerics;

namespace Ferrous.Guard;

/// <summary>
/// Power-of-two linear-probing hash index with backward-shift deletion mapping cache keys
/// to 1-based slot indices for <see cref="NativeSlabCache{TKey}"/>.
/// </summary>
internal readonly struct NativeSlabKeyIndex<TKey>
    where TKey : notnull
{
    private readonly int[] _entries;
    private readonly int _mask;

    public NativeSlabKeyIndex(int blockCount)
    {
        int size = ComputeIndexSize(blockCount);
        _entries = new int[size];
        _mask = size - 1;
    }

    public int GetSlotIndex(int tablePos) => _entries[tablePos] - 1;

    public int Find(
        NativeSlabCacheSlot<TKey>[] slots,
        TKey key,
        int hash,
        IEqualityComparer<TKey> comparer)
    {
        int pos = hash & _mask;
        for (int probed = 0; probed < _entries.Length; probed++)
        {
            int entry = _entries[pos];
            if (entry == 0)
            {
                return -1;
            }

            int slotIdx = entry - 1;
            if (slots[slotIdx].HashCode == hash && comparer.Equals(slots[slotIdx].Key, key))
            {
                return pos;
            }

            pos = (pos + 1) & _mask;
        }

        return -1;
    }

    public int FindSlot(int slotIdx, int hash)
    {
        int targetEntry = slotIdx + 1;
        int pos = hash & _mask;
        for (int probed = 0; probed < _entries.Length; probed++)
        {
            int entry = _entries[pos];
            if (entry == 0)
            {
                return -1;
            }

            if (entry == targetEntry)
            {
                return pos;
            }

            pos = (pos + 1) & _mask;
        }

        return -1;
    }

    public void Insert(int slotIdx, int hash)
    {
        int pos = hash & _mask;
        while (_entries[pos] != 0)
        {
            pos = (pos + 1) & _mask;
        }

        _entries[pos] = slotIdx + 1;
    }

    public void Remove(NativeSlabCacheSlot<TKey>[] slots, int hole)
    {
        int curr = (hole + 1) & _mask;
        while (_entries[curr] != 0)
        {
            int slotIdx = _entries[curr] - 1;
            int ideal = slots[slotIdx].HashCode & _mask;
            if (((curr - ideal) & _mask) >= ((curr - hole) & _mask))
            {
                _entries[hole] = _entries[curr];
                hole = curr;
            }

            curr = (curr + 1) & _mask;
        }

        _entries[hole] = 0;
    }

    public void Clear()
    {
        Array.Clear(_entries, 0, _entries.Length);
    }

    private static int ComputeIndexSize(int blockCount)
    {
        ulong doubled = checked((ulong)blockCount * 2UL);
        if (doubled > (ulong)(1 << 30))
        {
            return 1 << 30;
        }

        uint pow2 = BitOperations.RoundUpToPowerOf2(checked((uint)Math.Max(2UL, doubled)));
        return checked((int)pow2);
    }
}
