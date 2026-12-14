using System.Diagnostics.CodeAnalysis;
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

    private static readonly bool KeyCanBeNull = default(TKey) is null;

    private readonly Lock _gate = new();
    private readonly IEqualityComparer<TKey> _comparer;
    private NativeSlabBuffer _buffer;
    private NativeSlabCacheTable<TKey> _table;
    private int _totalActivePins;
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
        _buffer = new NativeSlabBuffer(blockSize, blockCount, alignment, maxBlockCount: 1 << 29);
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _table = new NativeSlabCacheTable<TKey>(blockCount);
    }

    /// <summary>Gets the maximum byte size of each cached block.</summary>
    public int BlockSize => _buffer.BlockSize;

    /// <summary>Gets the total fixed number of off-heap blocks in this cache.</summary>
    public int Capacity => _buffer.BlockCount;

    /// <summary>Gets the per-block alignment in bytes.</summary>
    public nuint Alignment => _buffer.Alignment;

    /// <summary>Gets the number of currently resident keys in the cache.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _table.ResidentCount;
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

            int tablePos = _table.Find(key, hash, _comparer);
            if (tablePos < 0)
            {
                pin = default;
                return false;
            }

            int slotIdx = _table.GetSlotIndex(tablePos);
            ref NativeSlabCacheSlot<TKey> slot = ref _table.GetSlot(slotIdx);
            if (slot.PinCount == int.MaxValue || _totalActivePins == int.MaxValue)
            {
                throw new InvalidOperationException("Maximum concurrent pin count reached for this NativeSlabCache.");
            }

            slot.Referenced = true;

            (ulong pinMask, ulong overflowToken) = slot.AcquirePinIdentity(ref _nextOverflowToken);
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
            return _table.Find(key, hash, _comparer) >= 0;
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
            throw new InvalidOperationException($"NativeSlabCache cannot store key: all {_buffer.BlockCount} off-heap blocks are currently pinned.");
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
        if (data.Length > _buffer.BlockSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(data),
                $"Payload length ({data.Length}) exceeds NativeSlabCache BlockSize ({_buffer.BlockSize}).");
        }

        int hash = _comparer.GetHashCode(key);
        evicted = false;
        evictedKey = default;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int existingPos = _table.Find(key, hash, _comparer);
            if (existingPos >= 0)
            {
                int existingSlot = _table.GetSlotIndex(existingPos);
                ref NativeSlabCacheSlot<TKey> existing = ref _table.GetSlot(existingSlot);
                if (existing.PinCount == 0)
                {
                    _buffer.WriteSlotBytes(existingSlot, data);
                    existing.PayloadLength = data.Length;
                    existing.Referenced = true;
                    return true;
                }

                // Existing slot is pinned by active readers: allocate/evict a fresh slot for copy-on-write!
                if (!_table.TryAcquireWritableSlot(out int newSlot, out evicted, out evictedKey))
                {
                    return false;
                }

                _table.DetachExistingSlotByIdentity(existingSlot, hash);
                _buffer.WriteSlotBytes(newSlot, data);
                _table.PopulateResident(newSlot, key, hash, data.Length);
                return true;
            }

            if (!_table.TryAcquireWritableSlot(out int slotIdx, out evicted, out evictedKey))
            {
                return false;
            }

            _buffer.WriteSlotBytes(slotIdx, data);
            _table.PopulateResident(slotIdx, key, hash, data.Length);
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

            int tablePos = _table.Find(key, hash, _comparer);
            if (tablePos < 0)
            {
                return false;
            }

            _table.RemoveAt(tablePos, _disposed);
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
            _table.ClearResident(_disposed);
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
            _table.MarkAllDisposed();
            if (_totalActivePins == 0)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }

        if (ptrToFree != 0)
        {
            NativeSlabBuffer.Free(ptrToFree);
            GC.SuppressFinalize(this);
        }
    }

    bool INativeSlabCacheOwner.IsPinValid(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        lock (_gate)
        {
            return _table.IsPinValid(_buffer.IsLive, slotIndex, generation, pinMask, overflowToken);
        }
    }

    ReadOnlySpan<byte> INativeSlabCacheOwner.GetPinnedSpan(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken, int payloadLength)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(
                !_table.IsPinValid(_buffer.IsLive, slotIndex, generation, pinMask, overflowToken),
                typeof(SlabCachePin));
            basePtr = _buffer.BasePointer;
        }

        return _buffer.GetBlockReadOnlySpan(basePtr, slotIndex, payloadLength);
    }

    void INativeSlabCacheOwner.Unpin(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _buffer.BlockCount)
            {
                return;
            }

            ref NativeSlabCacheSlot<TKey> slot = ref _table.GetSlot(slotIndex);
            if (!slot.TryConsumePin(generation, pinMask, overflowToken))
            {
                return;
            }

            _totalActivePins--;

            if (slot.PinCount == 0)
            {
                if (slot.State == NativeSlabCacheSlot<TKey>.StateDetached)
                {
                    _table.ReclaimUnpinned(slotIndex, _disposed);
                }
                else
                {
                    slot.ResetPinEpoch();
                }
            }

            if (_disposed && _totalActivePins == 0)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }

        NativeSlabBuffer.Free(ptrToFree);
    }

    private static void ThrowIfKeyNull(TKey key)
    {
        if (KeyCanBeNull && key is null)
        {
            ArgumentNullException.ThrowIfNull(key);
        }
    }

    /// <summary>Finalizer ensuring unmanaged slab memory is freed if the cache is abandoned without disposal.</summary>
    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeSlabCache()
    {
        NativeSlabBuffer.Free(_buffer.Detach());
    }

    private nint DetachNativeMemoryLocked()
    {
        _table.BumpAllGenerations();
        return _buffer.Detach();
    }
}
