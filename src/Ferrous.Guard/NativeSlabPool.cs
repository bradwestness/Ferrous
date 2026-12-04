using System.Numerics;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A thread-safe, bounded, fixed-size off-heap block pool backed by a single contiguous
/// <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> slab that the GC never scans.
/// Ideal for fixed-size I/O staging buffers, protocol buffers, pooled page/frame caches, and bounded-memory hot paths.
/// </summary>
/// <remarks>
/// <para>
/// Every block is padded to a multiple of <see cref="Alignment"/> (default 64 bytes) to eliminate
/// false sharing across concurrent holders. Each slot maintains an independent monotonic generation
/// counter so stale copied <see cref="SlabLease"/> values cannot release or read another caller's block.
/// </para>
/// <para>
/// If <see cref="Dispose"/> is called while leases are still checked out, new rentals immediately fail
/// with <see cref="ObjectDisposedException"/>, and freeing the underlying native slab is deferred until
/// the final active <see cref="SlabLease"/> is disposed so active holders never experience native
/// use-after-free.
/// </para>
/// </remarks>
public sealed class NativeSlabPool : IDisposable
{
    /// <summary>Default alignment in bytes for each slab block (64-byte cache line).</summary>
    public const int DefaultAlignment = 64;

    private readonly Lock _gate = new();
    private readonly int[] _freeStack;
    private readonly ulong[] _slotGenerations;
    private readonly bool[] _slotInUse;
    private readonly int _blockSize;
    private readonly int _blockCount;
    private readonly nuint _blockStride;
    private readonly nuint _alignment;
    private nint _basePtr;
    private int _freeCount;
    private int _activeLeaseCount;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="NativeSlabPool"/> with <paramref name="blockCount"/> fixed-size
    /// off-heap blocks of <paramref name="blockSize"/> bytes each.
    /// </summary>
    /// <param name="blockSize">Logical byte size of each rented block (must be greater than 0).</param>
    /// <param name="blockCount">Total number of fixed blocks in the pool (must be greater than 0).</param>
    /// <param name="alignment">Per-block memory alignment in bytes (must be a power of two; defaults to 64).</param>
    public NativeSlabPool(int blockSize, int blockCount, int alignment = DefaultAlignment)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockSize, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockCount, 0);
        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        _blockSize = blockSize;
        _blockCount = blockCount;
        _alignment = checked((nuint)alignment);

        nuint rawBlockSize = checked((nuint)blockSize);
        nuint mask = _alignment - 1;
        _blockStride = checked(rawBlockSize + mask) & ~mask;
        nuint totalBytes = checked(_blockStride * checked((nuint)blockCount));

        _freeStack = new int[blockCount];
        _slotGenerations = new ulong[blockCount];
        _slotInUse = new bool[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            _freeStack[i] = blockCount - 1 - i;
            _slotGenerations[i] = 1;
        }

        _freeCount = blockCount;

        // SAFETY: totalBytes > 0 and _alignment is a positive power of two; freed once all leases finish after Dispose().
        unsafe
        {
            _basePtr = (nint)NativeMemory.AlignedAlloc(totalBytes, _alignment);
        }
    }

    /// <summary>Gets the logical byte size of each block in this pool.</summary>
    public int BlockSize => _blockSize;

    /// <summary>Gets the total number of blocks pre-allocated by this pool.</summary>
    public int TotalBlocks => _blockCount;

    /// <summary>Gets the per-block memory alignment in bytes.</summary>
    public nuint Alignment => _alignment;

    /// <summary>Gets the number of blocks currently available for rent.</summary>
    public int AvailableBlocks
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _freeCount;
            }
        }
    }

    /// <summary>Gets the number of blocks currently checked out as active <see cref="SlabLease"/> values.</summary>
    public int ActiveLeases
    {
        get
        {
            lock (_gate)
            {
                return _activeLeaseCount;
            }
        }
    }

    /// <summary>Gets a value indicating whether <see cref="Dispose"/> has been called on this pool.</summary>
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
    /// Rents a fixed-size off-heap block from this pool.
    /// </summary>
    /// <param name="clearBlock">Whether to zero-fill the block before returning it (defaults to <see langword="false"/>).</param>
    /// <returns>A generation-guarded <see cref="SlabLease"/> that must be disposed.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the pool has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown if all blocks are currently checked out.</exception>
    [MustUse("Bind SlabLease to a 'using var' declaration so the off-heap block is returned to its NativeSlabPool.")]
    public SlabLease Rent(bool clearBlock = false)
    {
        if (!TryRent(out SlabLease lease, clearBlock))
        {
            throw new InvalidOperationException($"NativeSlabPool exhausted: all {_blockCount} blocks ({_blockSize} bytes each) are currently checked out.");
        }

        return lease;
    }

    /// <summary>
    /// Attempts to rent a fixed-size off-heap block without throwing when exhausted.
    /// </summary>
    /// <param name="lease">When this method returns <see langword="true"/>, the rented <see cref="SlabLease"/>; otherwise <see langword="default"/>.</param>
    /// <param name="clearBlock">Whether to zero-fill the block before returning it (defaults to <see langword="false"/>).</param>
    /// <returns><see langword="true"/> if a block was available; <see langword="false"/> if the pool is exhausted.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the pool has been disposed.</exception>
    [MustUse("Check whether TryRent succeeded and dispose the SlabLease if rented.")]
    public bool TryRent(out SlabLease lease, bool clearBlock = false)
    {
        int slotIndex;
        ulong generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_freeCount == 0)
            {
                lease = default;
                return false;
            }

            _freeCount--;
            slotIndex = _freeStack[_freeCount];
            _slotInUse[slotIndex] = true;
            generation = _slotGenerations[slotIndex];
            _activeLeaseCount++;
        }

        if (clearBlock)
        {
            GetBlockSpanUnchecked(slotIndex).Clear();
        }

        lease = new SlabLease(this, slotIndex, generation);
        return true;
    }

    /// <summary>
    /// Marks this pool as disposed so no further rentals succeed, and frees the underlying native slab
    /// immediately if no leases are active—or automatically once the last active <see cref="SlabLease"/>
    /// is disposed. Subsequent calls are safe no-ops.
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
            _freeCount = 0;
            if (_activeLeaseCount == 0)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }

        FreeNativeMemory(ptrToFree);
    }

    internal bool IsLeaseValid(int slotIndex, ulong generation)
    {
        lock (_gate)
        {
            return _basePtr != 0
                && slotIndex >= 0
                && slotIndex < _blockCount
                && _slotInUse[slotIndex]
                && _slotGenerations[slotIndex] == generation;
        }
    }

    internal Span<byte> GetLeaseSpan(int slotIndex, ulong generation)
    {
        nint basePtr;
        lock (_gate)
        {
            bool invalid = _basePtr == 0
                || slotIndex < 0
                || slotIndex >= _blockCount
                || !_slotInUse[slotIndex]
                || _slotGenerations[slotIndex] != generation;
            ObjectDisposedException.ThrowIf(invalid, typeof(SlabLease));

            basePtr = _basePtr;
        }

        nuint offset = checked((nuint)slotIndex) * _blockStride;

        // SAFETY: Slot was verified live under _gate and native memory cannot be freed while _slotInUse[slotIndex] is true.
        unsafe
        {
            return new Span<byte>((byte*)basePtr + offset, _blockSize);
        }
    }

    internal void Return(int slotIndex, ulong generation)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0
                || slotIndex >= _blockCount
                || !_slotInUse[slotIndex]
                || _slotGenerations[slotIndex] != generation)
            {
                return;
            }

            _slotInUse[slotIndex] = false;
            _slotGenerations[slotIndex] = checked(generation + 1);
            _activeLeaseCount--;

            if (_disposed)
            {
                if (_activeLeaseCount == 0)
                {
                    ptrToFree = DetachNativeMemoryLocked();
                }
            }
            else
            {
                _freeStack[_freeCount] = slotIndex;
                _freeCount++;
            }
        }

        FreeNativeMemory(ptrToFree);
    }

    private Span<byte> GetBlockSpanUnchecked(int slotIndex)
    {
        nuint offset = checked((nuint)slotIndex) * _blockStride;

        // SAFETY: Caller holds an active lease on slotIndex, preventing native memory from being freed.
        unsafe
        {
            return new Span<byte>((byte*)_basePtr + offset, _blockSize);
        }
    }

    private nint DetachNativeMemoryLocked()
    {
        for (int i = 0; i < _blockCount; i++)
        {
            _slotGenerations[i] = checked(_slotGenerations[i] + 1);
        }

        nint ptr = _basePtr;
        _basePtr = 0;
        return ptr;
    }

    private static void FreeNativeMemory(nint ptr)
    {
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated by NativeMemory.AlignedAlloc and detached once _activeLeaseCount reached 0.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
    }
}
