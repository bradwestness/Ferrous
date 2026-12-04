using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Ferrous.Concurrency;

internal sealed class ClockCacheShard<TKey, TValue>
    where TKey : notnull
{
    private const int StateEmpty = 0;
    private const int StateOccupied = 1;
    private const int MaxLockFreeRetries = 8;

    private readonly Lock _writeGate = new();
    private readonly Slot[] _slots;
    private readonly int _mask;
    private readonly int _maxCount;
    private readonly IEqualityComparer<TKey> _comparer;
    private long _seq;
    private int _count;
    private int _clockHand;

    public ClockCacheShard(int maxCount, IEqualityComparer<TKey> comparer)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCount, 1 << 29);
        _maxCount = maxCount;
        _comparer = comparer;
        int tableSize = ComputeTableSize(maxCount);
        _slots = new Slot[tableSize];
        _mask = tableSize - 1;
    }

    public int Capacity => _maxCount;

    public int Count => Volatile.Read(ref _count);

    public bool TryGet(TKey key, int mixedHash, [MaybeNullWhen(false)] out TValue value)
    {
        for (int attempt = 0; attempt < MaxLockFreeRetries; attempt++)
        {
            long seq1 = Volatile.Read(ref _seq);
            if ((seq1 & 1) != 0)
            {
                Thread.SpinWait(1 << attempt);
                continue;
            }

            if (TryProbeLockFree(key, mixedHash, seq1, markReferenced: true, out value, out bool seqChanged))
            {
                return true;
            }

            if (!seqChanged)
            {
                value = default;
                return false;
            }
        }

        return TryGetUnderLock(key, mixedHash, markReferenced: true, out value);
    }

    public bool TryPeek(TKey key, int mixedHash, [MaybeNullWhen(false)] out TValue value)
    {
        for (int attempt = 0; attempt < MaxLockFreeRetries; attempt++)
        {
            long seq1 = Volatile.Read(ref _seq);
            if ((seq1 & 1) != 0)
            {
                Thread.SpinWait(1 << attempt);
                continue;
            }

            if (TryProbeLockFree(key, mixedHash, seq1, markReferenced: false, out value, out bool seqChanged))
            {
                return true;
            }

            if (!seqChanged)
            {
                value = default;
                return false;
            }
        }

        return TryGetUnderLock(key, mixedHash, markReferenced: false, out value);
    }

    public bool Set(
        TKey key,
        TValue value,
        int mixedHash,
        [MaybeNullWhen(false)] out TKey evictedKey,
        [MaybeNullWhen(false)] out TValue evictedValue)
    {
        lock (_writeGate)
        {
            int existing = FindSlotLocked(key, mixedHash);
            if (existing >= 0)
            {
                BeginWriteLocked();
                try
                {
                    _slots[existing].Value = value;
                    _slots[existing].Referenced = 1;
                }
                finally
                {
                    EndWriteLocked();
                }

                evictedKey = default;
                evictedValue = default;
                return false;
            }

            bool evicted = false;
            evictedKey = default;
            evictedValue = default;

            BeginWriteLocked();
            try
            {
                if (_count == _maxCount)
                {
                    int victim = SelectClockVictimLocked();
                    evicted = true;
                    evictedKey = _slots[victim].Key;
                    evictedValue = _slots[victim].Value;
                    RemoveAtLocked(victim);
                }

                InsertNewLocked(key, value, mixedHash);
            }
            finally
            {
                EndWriteLocked();
            }

            return evicted;
        }
    }

    public bool TryRemove(TKey key, int mixedHash, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_writeGate)
        {
            int idx = FindSlotLocked(key, mixedHash);
            if (idx < 0)
            {
                value = default;
                return false;
            }

            value = _slots[idx].Value;
            BeginWriteLocked();
            try
            {
                RemoveAtLocked(idx);
            }
            finally
            {
                EndWriteLocked();
            }

            return true;
        }
    }

    public void Clear()
    {
        lock (_writeGate)
        {
            if (_count == 0)
            {
                return;
            }

            BeginWriteLocked();
            try
            {
                Array.Clear(_slots, 0, _slots.Length);
                _count = 0;
                _clockHand = 0;
            }
            finally
            {
                EndWriteLocked();
            }
        }
    }

    private bool TryProbeLockFree(
        TKey key,
        int mixedHash,
        long seq1,
        bool markReferenced,
        [MaybeNullWhen(false)] out TValue value,
        out bool seqChanged)
    {
        int idx = mixedHash & _mask;
        for (int probed = 0; probed < _slots.Length; probed++)
        {
            ref Slot slot = ref _slots[idx];
            int state = Volatile.Read(ref slot.State);
            if (state == StateEmpty)
            {
                Interlocked.MemoryBarrier();
                seqChanged = Volatile.Read(ref _seq) != seq1;
                value = default;
                return false;
            }

            int slotHash = Volatile.Read(ref slot.HashCode);
            if (slotHash == mixedHash)
            {
                TKey candidateKey = slot.Key;
                TValue candidateValue = slot.Value;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _seq) != seq1)
                {
                    seqChanged = true;
                    value = default;
                    return false;
                }

                if (_comparer.Equals(candidateKey, key))
                {
                    if (markReferenced && Volatile.Read(ref slot.Referenced) == 0 && Volatile.Read(ref _seq) == seq1)
                    {
                        Volatile.Write(ref slot.Referenced, 1);
                    }

                    seqChanged = false;
                    value = candidateValue;
                    return true;
                }
            }

            idx = (idx + 1) & _mask;
        }

        Interlocked.MemoryBarrier();
        seqChanged = Volatile.Read(ref _seq) != seq1;
        value = default;
        return false;
    }

    private bool TryGetUnderLock(TKey key, int mixedHash, bool markReferenced, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_writeGate)
        {
            int idx = FindSlotLocked(key, mixedHash);
            if (idx < 0)
            {
                value = default;
                return false;
            }

            if (markReferenced)
            {
                _slots[idx].Referenced = 1;
            }

            value = _slots[idx].Value;
            return true;
        }
    }

    private int FindSlotLocked(TKey key, int mixedHash)
    {
        int idx = mixedHash & _mask;
        for (int probed = 0; probed < _slots.Length; probed++)
        {
            ref Slot slot = ref _slots[idx];
            if (slot.State == StateEmpty)
            {
                return -1;
            }

            if (slot.HashCode == mixedHash && _comparer.Equals(slot.Key, key))
            {
                return idx;
            }

            idx = (idx + 1) & _mask;
        }

        return -1;
    }

    private int SelectClockVictimLocked()
    {
        int hand = _clockHand;
        while (true)
        {
            ref Slot slot = ref _slots[hand];
            if (slot.State == StateOccupied)
            {
                if (Volatile.Read(ref slot.Referenced) != 0)
                {
                    Volatile.Write(ref slot.Referenced, 0);
                }
                else
                {
                    _clockHand = (hand + 1) & _mask;
                    return hand;
                }
            }

            hand = (hand + 1) & _mask;
        }
    }

    private void InsertNewLocked(TKey key, TValue value, int mixedHash)
    {
        int idx = mixedHash & _mask;
        while (_slots[idx].State == StateOccupied)
        {
            idx = (idx + 1) & _mask;
        }

        ref Slot slot = ref _slots[idx];
        slot.Key = key;
        slot.Value = value;
        slot.HashCode = mixedHash;
        slot.Referenced = 1;
        slot.State = StateOccupied;
        _count++;
    }

    private void RemoveAtLocked(int hole)
    {
        int curr = (hole + 1) & _mask;
        while (_slots[curr].State == StateOccupied)
        {
            int ideal = _slots[curr].HashCode & _mask;
            if (((curr - ideal) & _mask) >= ((curr - hole) & _mask))
            {
                _slots[hole] = _slots[curr];
                hole = curr;
            }

            curr = (curr + 1) & _mask;
        }

        _slots[hole] = default;
        _count--;
    }

    private void BeginWriteLocked()
    {
        Volatile.Write(ref _seq, unchecked(_seq + 1));
        Interlocked.MemoryBarrier();
    }

    private void EndWriteLocked()
    {
        Interlocked.MemoryBarrier();
        Volatile.Write(ref _seq, unchecked(_seq + 1));
    }

    private static int ComputeTableSize(int maxCount)
    {
        ulong doubled = checked((ulong)maxCount * 2UL);
        if (doubled > (ulong)(1 << 30))
        {
            return 1 << 30;
        }

        uint pow2 = BitOperations.RoundUpToPowerOf2(checked((uint)Math.Max(2UL, doubled)));
        return checked((int)pow2);
    }

    private struct Slot
    {
        public int State;
        public int Referenced;
        public int HashCode;
        public TKey Key;
        public TValue Value;
    }
}
