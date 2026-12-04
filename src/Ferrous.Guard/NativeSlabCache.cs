using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A thread-safe, bounded, off-heap fixed-block CLOCK cache backed by a single contiguous
/// <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> slab that the GC never scans, with
/// ref-counted, zero-copy <see cref="SlabCachePin"/> read handles.
/// </summary>
/// <remarks>
/// <para>
/// Unlike managed caches that allocate a separate <c>byte[]</c> per cached entry,
/// <see cref="NativeSlabCache{TKey}"/> stores every cached byte payload in a pre-allocated,
/// cache-line-aligned native slab. Callers acquire a <see cref="SlabCachePin"/> via
/// <see cref="TryGet"/> and read its <see cref="SlabCachePin.Span"/> with zero copies and zero locks
/// held during the read.
/// </para>
/// <para>
/// Pinned blocks are never overwritten by concurrent CLOCK eviction or updates: updating a key whose
/// current block is pinned performs copy-on-write into a fresh slot and detaches the old slot until
/// its final reader unpins it. Calling <see cref="Dispose"/> while pins are active immediately rejects
/// new operations and defers <see cref="NativeMemory.AlignedFree"/> until the last pin is disposed.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The cache key type.</typeparam>
public sealed class NativeSlabCache<TKey> : INativeSlabCacheOwner, IDisposable
    where TKey : notnull
{
    /// <summary>Default per-block alignment in bytes (64-byte cache line).</summary>
    public const int DefaultAlignment = 64;

    private const int StateEmpty = 0;
    private const int StateResident = 1;
    private const int StateDetached = 2;

    private static readonly bool KeyCanBeNull = default(TKey) is null;

    private readonly Lock _gate = new();
    private readonly SlotMeta[] _slots;
    private readonly int[] _index;
    private readonly int _indexMask;
    private readonly int[] _freeStack;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly int _blockSize;
    private readonly int _blockCount;
    private readonly nuint _blockStride;
    private readonly nuint _alignment;
    private nint _basePtr;
    private int _freeCount;
    private int _residentCount;
    private int _totalActivePins;
    private int _clockHand;
    private ulong _nextOverflowToken;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="NativeSlabCache{TKey}"/> with <paramref name="blockCount"/> off-heap
    /// blocks of up to <paramref name="blockSize"/> bytes each.
    /// </summary>
    /// <param name="blockSize">Maximum byte size per cached entry (must be greater than 0).</param>
    /// <param name="blockCount">Total fixed number of off-heap blocks in the cache (must be greater than 0).</param>
    /// <param name="alignment">Per-block memory alignment in bytes (positive power of two; defaults to 64).</param>
    /// <param name="comparer">Optional key equality comparer (defaults to <see cref="EqualityComparer{T}.Default"/>).</param>
    public NativeSlabCache(
        int blockSize,
        int blockCount,
        int alignment = DefaultAlignment,
        IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockSize, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockCount, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockCount, 1 << 29);
        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        _blockSize = blockSize;
        _blockCount = blockCount;
        _alignment = checked((nuint)alignment);
        _comparer = comparer ?? EqualityComparer<TKey>.Default;

        nuint rawBlockSize = checked((nuint)blockSize);
        nuint mask = _alignment - 1;
        _blockStride = checked(rawBlockSize + mask) & ~mask;
        nuint totalBytes = checked(_blockStride * checked((nuint)blockCount));

        _slots = new SlotMeta[blockCount];
        _freeStack = new int[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            _slots[i].Generation = 1;
            _freeStack[i] = blockCount - 1 - i;
        }

        _freeCount = blockCount;

        int indexSize = ComputeIndexSize(blockCount);
        _index = new int[indexSize];
        _indexMask = indexSize - 1;

        // SAFETY: totalBytes > 0 and _alignment is a positive power of two; freed once all pins finish after Dispose().
        unsafe
        {
            _basePtr = (nint)NativeMemory.AlignedAlloc(totalBytes, _alignment);
        }
    }

    /// <summary>Gets the maximum byte size of each cached block.</summary>
    public int BlockSize => _blockSize;

    /// <summary>Gets the total fixed number of off-heap blocks in this cache.</summary>
    public int Capacity => _blockCount;

    /// <summary>Gets the per-block alignment in bytes.</summary>
    public nuint Alignment => _alignment;

    /// <summary>Gets the number of currently resident keys in the cache.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _residentCount;
            }
        }
    }

    /// <summary>Gets the total number of currently active <see cref="SlabCachePin"/> read pins.</summary>
    public int ActivePins
    {
        get
        {
            lock (_gate)
            {
                return _totalActivePins;
            }
        }
    }

    /// <summary>Gets a value indicating whether <see cref="Dispose"/> has been called.</summary>
    public bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Looks up <paramref name="key"/> and, if resident, pins its off-heap block for zero-copy reading.
    /// </summary>
    /// <param name="key">The key to look up.</param>
    /// <param name="pin">When this method returns <see langword="true"/>, a <see cref="SlabCachePin"/> that must be disposed.</param>
    /// <returns><see langword="true"/> if found and pinned; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the cache has been disposed.</exception>
    [MustUse("Check whether TryGet succeeded and dispose the SlabCachePin when done reading.")]
    public bool TryGet(TKey key, out SlabCachePin pin)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int tablePos = FindInIndexLocked(key, hash);
            if (tablePos < 0)
            {
                pin = default;
                return false;
            }

            int slotIdx = _index[tablePos] - 1;
            ref SlotMeta slot = ref _slots[slotIdx];
            if (slot.PinCount == int.MaxValue || _totalActivePins == int.MaxValue)
            {
                throw new InvalidOperationException("Maximum concurrent pin count reached for this NativeSlabCache.");
            }

            slot.Referenced = true;

            (ulong pinMask, ulong overflowToken) = AcquirePinIdentityLocked(ref slot);
            slot.PinCount++;
            _totalActivePins++;

            pin = new SlabCachePin(this, slotIdx, slot.Generation, pinMask, overflowToken, slot.PayloadLength);
            return true;
        }
    }

    /// <summary>Determines whether <paramref name="key"/> is currently resident without pinning or altering CLOCK bits.</summary>
    /// <param name="key">The key to check.</param>
    /// <returns><see langword="true"/> if resident; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the cache has been disposed.</exception>
    public bool ContainsKey(TKey key)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return FindInIndexLocked(key, hash) >= 0;
        }
    }

    /// <summary>
    /// Stores <paramref name="data"/> under <paramref name="key"/>, evicting an unpinned entry via CLOCK if full.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="data">The payload bytes to copy into the off-heap block (length must be <c>&lt;= BlockSize</c>).</param>
    /// <exception cref="ObjectDisposedException">Thrown if the cache has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="data"/> exceeds <see cref="BlockSize"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown if all blocks are currently pinned and no slot can be evicted.</exception>
    public void Set(TKey key, ReadOnlySpan<byte> data)
    {
        if (!TrySet(key, data))
        {
            throw new InvalidOperationException($"NativeSlabCache cannot store key: all {_blockCount} off-heap blocks are currently pinned.");
        }
    }

    /// <summary>
    /// Attempts to store <paramref name="data"/> under <paramref name="key"/> without throwing if all blocks are pinned.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="data">The payload bytes to copy into the off-heap block (length must be <c>&lt;= BlockSize</c>).</param>
    /// <returns><see langword="true"/> if stored; <see langword="false"/> if every block is currently pinned.</returns>
    public bool TrySet(TKey key, ReadOnlySpan<byte> data)
    {
        return TrySet(key, data, out _, out _);
    }

    /// <summary>
    /// Attempts to store <paramref name="data"/> under <paramref name="key"/>, reporting whether an unpinned
    /// key was evicted via CLOCK to make room.
    /// </summary>
    /// <param name="key">The key to store.</param>
    /// <param name="data">The payload bytes to copy into the off-heap block (length must be <c>&lt;= BlockSize</c>).</param>
    /// <param name="evicted">When this method returns <see langword="true"/>, indicates whether an older key was evicted.</param>
    /// <param name="evictedKey">When <paramref name="evicted"/> is <see langword="true"/>, the evicted key.</param>
    /// <returns><see langword="true"/> if stored; <see langword="false"/> if every block is currently pinned.</returns>
    public bool TrySet(
        TKey key,
        ReadOnlySpan<byte> data,
        out bool evicted,
        [MaybeNull] out TKey evictedKey)
    {
        ThrowIfKeyNull(key);
        if (data.Length > _blockSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(data),
                $"Payload length ({data.Length}) exceeds NativeSlabCache BlockSize ({_blockSize}).");
        }

        int hash = _comparer.GetHashCode(key);
        evicted = false;
        evictedKey = default;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int existingPos = FindInIndexLocked(key, hash);
            if (existingPos >= 0)
            {
                int existingSlot = _index[existingPos] - 1;
                if (_slots[existingSlot].PinCount == 0)
                {
                    WriteSlotBytesLocked(existingSlot, data);
                    _slots[existingSlot].PayloadLength = data.Length;
                    _slots[existingSlot].Referenced = true;
                    return true;
                }

                // Existing slot is pinned by active readers: allocate/evict a fresh slot for copy-on-write!
                if (!TryAcquireWritableSlotLocked(out int newSlot, out evicted, out evictedKey))
                {
                    return false;
                }

                // Re-locate existingSlot by slot identity: CLOCK eviction above may have backward-shifted
                // _index and moved existingSlot to an earlier probe position.
                int currentPos = FindSlotInIndexLocked(existingSlot, hash);
                if (currentPos >= 0)
                {
                    RemoveFromIndexLocked(currentPos);
                }

                // Detach old pinned slot (its memory stays live until last reader unpins it)
                _slots[existingSlot].State = StateDetached;
                _residentCount--;

                PopulateResidentSlotLocked(newSlot, key, hash, data);
                return true;
            }

            if (!TryAcquireWritableSlotLocked(out int slotIdx, out evicted, out evictedKey))
            {
                return false;
            }

            PopulateResidentSlotLocked(slotIdx, key, hash, data);
            return true;
        }
    }

    /// <summary>
    /// Removes <paramref name="key"/> from the cache index. If readers currently pin its block,
    /// the block stays live until the final pin is disposed and is then automatically reclaimed.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <returns><see langword="true"/> if the key was resident and removed; otherwise <see langword="false"/>.</returns>
    public bool Remove(TKey key)
    {
        ThrowIfKeyNull(key);
        int hash = _comparer.GetHashCode(key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int tablePos = FindInIndexLocked(key, hash);
            if (tablePos < 0)
            {
                return false;
            }

            int slotIdx = _index[tablePos] - 1;
            RemoveFromIndexLocked(tablePos);
            _residentCount--;
            DetachOrReclaimSlotLocked(slotIdx);
            return true;
        }
    }

    /// <summary>
    /// Removes all resident keys from the cache. Unpinned blocks return to the freelist immediately;
    /// pinned blocks remain valid for active readers and are reclaimed automatically once unpinned.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_residentCount == 0)
            {
                return;
            }

            Array.Clear(_index, 0, _index.Length);
            _residentCount = 0;

            for (int i = 0; i < _blockCount; i++)
            {
                if (_slots[i].State == StateResident)
                {
                    DetachOrReclaimSlotLocked(i);
                }
            }
        }
    }

    /// <summary>
    /// Marks this cache as disposed so no further operations succeed, and frees the underlying native
    /// slab immediately if no <see cref="SlabCachePin"/> handles are active—or automatically once the
    /// last active pin is disposed. Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Array.Clear(_index, 0, _index.Length);
            _residentCount = 0;
            _freeCount = 0;

            for (int i = 0; i < _blockCount; i++)
            {
                if (_slots[i].State == StateResident)
                {
                    _slots[i].State = _slots[i].PinCount > 0 ? StateDetached : StateEmpty;
                }
            }

            if (_totalActivePins == 0)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }

        if (ptrToFree != 0)
        {
            FreeNativeMemory(ptrToFree);
            GC.SuppressFinalize(this);
        }
    }

    bool INativeSlabCacheOwner.IsPinValid(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        lock (_gate)
        {
            return IsPinValidLocked(slotIndex, generation, pinMask, overflowToken);
        }
    }

    ReadOnlySpan<byte> INativeSlabCacheOwner.GetPinnedSpan(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken, int payloadLength)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsPinValidLocked(slotIndex, generation, pinMask, overflowToken), typeof(SlabCachePin));
            basePtr = _basePtr;
        }

        nuint offset = checked((nuint)slotIndex) * _blockStride;

        // SAFETY: Pin was verified active under _gate; native slab cannot be freed or overwritten while PinCount > 0.
        unsafe
        {
            return new ReadOnlySpan<byte>((byte*)basePtr + offset, payloadLength);
        }
    }

    void INativeSlabCacheOwner.Unpin(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _blockCount)
            {
                return;
            }

            ref SlotMeta slot = ref _slots[slotIndex];
            if (slot.Generation != generation || slot.PinCount <= 0)
            {
                return;
            }

            if (pinMask != 0)
            {
                if ((slot.ActivePinMask & pinMask) == 0)
                {
                    return;
                }

                slot.ActivePinMask &= ~pinMask;
            }
            else if (overflowToken == 0 || slot.OverflowTokens is null || !slot.OverflowTokens.Remove(overflowToken))
            {
                return;
            }

            slot.PinCount--;
            _totalActivePins--;

            if (slot.PinCount == 0)
            {
                if (slot.State == StateDetached)
                {
                    ReclaimUnpinnedSlotLocked(slotIndex);
                }
                else
                {
                    // Bump generation and reset issued mask whenever the pin epoch drains to zero,
                    // ensuring no stale pin copy from an earlier epoch can ever collide with future pins.
                    slot.Generation = checked(slot.Generation + 1);
                    slot.IssuedPinMask = 0;
                    slot.ActivePinMask = 0;
                    slot.OverflowTokens?.Clear();
                }
            }

            if (_disposed && _totalActivePins == 0)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }

        FreeNativeMemory(ptrToFree);
    }

    private bool IsPinValidLocked(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        if (_basePtr == 0 || slotIndex < 0 || slotIndex >= _blockCount)
        {
            return false;
        }

        ref SlotMeta slot = ref _slots[slotIndex];
        if (slot.Generation != generation || slot.PinCount <= 0)
        {
            return false;
        }

        return pinMask != 0
            ? (slot.ActivePinMask & pinMask) != 0
            : overflowToken != 0 && slot.OverflowTokens is { } tokens && tokens.Contains(overflowToken);
    }

    private (ulong PinMask, ulong OverflowToken) AcquirePinIdentityLocked(ref SlotMeta slot)
    {
        if (slot.IssuedPinMask != ulong.MaxValue)
        {
            int bit = BitOperations.TrailingZeroCount(~slot.IssuedPinMask);
            ulong mask = 1UL << bit;
            slot.IssuedPinMask |= mask;
            slot.ActivePinMask |= mask;
            return (mask, 0);
        }

        ulong token = checked(++_nextOverflowToken);
        slot.OverflowTokens ??= [];
        slot.OverflowTokens.Add(token);
        return (0, token);
    }

    private bool TryAcquireWritableSlotLocked(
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
        int maxScans = _blockCount * 2;
        for (int scanned = 0; scanned < maxScans; scanned++)
        {
            int candidate = _clockHand;
            _clockHand = candidate + 1 == _blockCount ? 0 : candidate + 1;

            ref SlotMeta slot = ref _slots[candidate];
            if (slot.State != StateResident || slot.PinCount > 0)
            {
                continue;
            }

            if (slot.Referenced)
            {
                slot.Referenced = false;
                continue;
            }

            // Found unpinned, unreferenced victim — locate by slot identity (safe even for non-reflexive keys like NaN)
            int tablePos = FindSlotInIndexLocked(candidate, slot.HashCode);
            if (tablePos >= 0)
            {
                RemoveFromIndexLocked(tablePos);
            }

            evicted = true;
            evictedKey = slot.Key;
            _residentCount--;
            ulong nextGen = checked(slot.Generation + 1);
            slot = new SlotMeta { Generation = nextGen, State = StateEmpty };
            slotIdx = candidate;
            return true;
        }

        slotIdx = -1;
        return false;
    }

    private void PopulateResidentSlotLocked(int slotIdx, TKey key, int hash, ReadOnlySpan<byte> data)
    {
        WriteSlotBytesLocked(slotIdx, data);
        ref SlotMeta slot = ref _slots[slotIdx];
        slot.Key = key;
        slot.HashCode = hash;
        slot.PayloadLength = data.Length;
        slot.State = StateResident;
        slot.Referenced = true;
        slot.PinCount = 0;
        slot.IssuedPinMask = 0;
        slot.ActivePinMask = 0;
        slot.OverflowTokens?.Clear();

        InsertIntoIndexLocked(slotIdx, hash);
        _residentCount++;
    }

    private void DetachOrReclaimSlotLocked(int slotIdx)
    {
        if (_slots[slotIdx].PinCount > 0)
        {
            _slots[slotIdx].State = StateDetached;
        }
        else
        {
            ReclaimUnpinnedSlotLocked(slotIdx);
        }
    }

    private void ReclaimUnpinnedSlotLocked(int slotIdx)
    {
        ref SlotMeta slot = ref _slots[slotIdx];
        ulong nextGen = checked(slot.Generation + 1);
        slot = new SlotMeta { Generation = nextGen, State = StateEmpty };
        if (!_disposed)
        {
            _freeStack[_freeCount] = slotIdx;
            _freeCount++;
        }
    }

    private void WriteSlotBytesLocked(int slotIdx, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        nuint offset = checked((nuint)slotIdx) * _blockStride;

        // SAFETY: Caller verified _basePtr is live, slotIdx is owned/unpinned, and data.Length <= _blockSize.
        unsafe
        {
            data.CopyTo(new Span<byte>((byte*)_basePtr + offset, _blockSize));
        }
    }

    private static void ThrowIfKeyNull(TKey key)
    {
        if (KeyCanBeNull && key is null)
        {
            ArgumentNullException.ThrowIfNull(key);
        }
    }

    private int FindInIndexLocked(TKey key, int hash)
    {
        int pos = hash & _indexMask;
        for (int probed = 0; probed < _index.Length; probed++)
        {
            int entry = _index[pos];
            if (entry == 0)
            {
                return -1;
            }

            int slotIdx = entry - 1;
            if (_slots[slotIdx].HashCode == hash && _comparer.Equals(_slots[slotIdx].Key, key))
            {
                return pos;
            }

            pos = (pos + 1) & _indexMask;
        }

        return -1;
    }

    private int FindSlotInIndexLocked(int slotIdx, int hash)
    {
        int targetEntry = slotIdx + 1;
        int pos = hash & _indexMask;
        for (int probed = 0; probed < _index.Length; probed++)
        {
            int entry = _index[pos];
            if (entry == 0)
            {
                return -1;
            }

            if (entry == targetEntry)
            {
                return pos;
            }

            pos = (pos + 1) & _indexMask;
        }

        return -1;
    }

    private void InsertIntoIndexLocked(int slotIdx, int hash)
    {
        int pos = hash & _indexMask;
        while (_index[pos] != 0)
        {
            pos = (pos + 1) & _indexMask;
        }

        _index[pos] = slotIdx + 1;
    }

    private void RemoveFromIndexLocked(int hole)
    {
        int curr = (hole + 1) & _indexMask;
        while (_index[curr] != 0)
        {
            int slotIdx = _index[curr] - 1;
            int ideal = _slots[slotIdx].HashCode & _indexMask;
            if (((curr - ideal) & _indexMask) >= ((curr - hole) & _indexMask))
            {
                _index[hole] = _index[curr];
                hole = curr;
            }

            curr = (curr + 1) & _indexMask;
        }

        _index[hole] = 0;
    }

    /// <summary>Finalizer ensuring unmanaged slab memory is freed if the cache is abandoned without disposal.</summary>
    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeSlabCache()
    {
        FreeNativeMemory(Interlocked.Exchange(ref _basePtr, 0));
    }

    private nint DetachNativeMemoryLocked()
    {
        for (int i = 0; i < _blockCount; i++)
        {
            _slots[i].Generation = checked(_slots[i].Generation + 1);
        }

        return Interlocked.Exchange(ref _basePtr, 0);
    }

    private static void FreeNativeMemory(nint ptr)
    {
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated by NativeMemory.AlignedAlloc and detached once _totalActivePins reached 0.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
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

    private struct SlotMeta
    {
        public TKey Key;
        public int HashCode;
        public int PayloadLength;
        public int State;
        public int PinCount;
        public ulong Generation;
        public ulong IssuedPinMask;
        public ulong ActivePinMask;
        public HashSet<ulong>? OverflowTokens;
        public bool Referenced;
    }
}
