using System.Buffers;
using System.Diagnostics.CodeAnalysis;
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
/// counter so stale copied <see cref="SlabLease"/> values cannot release or access another caller's block.
/// </para>
/// <para>
/// If <see cref="Dispose"/> is called while leases or pinned <see cref="MemoryHandle"/> instances are
/// still active, new rentals immediately fail with <see cref="ObjectDisposedException"/>, and freeing
/// the underlying native slab is deferred until the final active lease and pin are released so active
/// holders never experience native use-after-free.
/// </para>
/// <para>
/// Supports zero-pinning <see cref="Memory{T}"/> and <see cref="IMemoryOwner{T}"/> interop via
/// <see cref="SlabLease.Memory"/>, <see cref="RentMemory"/>, <see cref="TryRentMemory"/>, and
/// <see cref="AsMemoryPool"/>. Because the slab already resides off-heap, <see cref="Memory{T}.Pin"/>
/// never allocates a GC <see cref="GCHandle"/> and instead issues a pooled per-pin token whose
/// reference count prevents recycling or freeing the block until unpinned. Because backing
/// <see cref="MemoryManager{T}"/> instances are pooled one per slot for zero steady-state allocations
/// (matching <see cref="MemoryPool{T}"/>), callers must not retain or re-dispose extracted
/// <see cref="Memory{T}"/> values or pooled <see cref="IMemoryOwner{T}"/> references after disposal.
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
    private readonly bool[] _slotOwnedByMemoryOwner;
    private readonly int[] _slotPinCounts;
    private readonly NativeSlabMemoryManager?[] _managers;
    private readonly NativeSlabPinToken?[] _slotPinTokenHeads;
    private readonly int _blockSize;
    private readonly int _blockCount;
    private readonly nuint _blockStride;
    private readonly nuint _alignment;
    private nint _basePtr;
    private int _freeCount;
    private int _activeLeaseCount;
    private int _totalPinCount;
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
        _slotOwnedByMemoryOwner = new bool[blockCount];
        _slotPinCounts = new int[blockCount];
        _managers = new NativeSlabMemoryManager?[blockCount];
        _slotPinTokenHeads = new NativeSlabPinToken?[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            _freeStack[i] = blockCount - 1 - i;
            _slotGenerations[i] = 1;
        }

        _freeCount = blockCount;

        // SAFETY: totalBytes > 0 and _alignment is a positive power of two; freed once all leases and pins finish after Dispose().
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

    /// <summary>Gets the number of blocks currently checked out as active <see cref="SlabLease"/> or <see cref="IMemoryOwner{T}"/> rentals.</summary>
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

    /// <summary>Gets the total number of active zero-pinning <see cref="MemoryHandle"/> pins across all blocks in this pool.</summary>
    public int ActivePins
    {
        get
        {
            lock (_gate)
            {
                return _totalPinCount;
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
    /// <exception cref="InvalidOperationException">Thrown if all blocks are currently checked out or pinned.</exception>
    [MustUse("Bind SlabLease to a 'using var' declaration so the off-heap block is returned to its NativeSlabPool.")]
    public SlabLease Rent(bool clearBlock = false)
    {
        if (!TryRent(out SlabLease lease, clearBlock))
        {
            throw new InvalidOperationException($"NativeSlabPool exhausted: all {_blockCount} blocks ({_blockSize} bytes each) are currently checked out or pinned.");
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
        nint basePtr;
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
            _slotInUse[slotIndex] = !clearBlock;
            _slotOwnedByMemoryOwner[slotIndex] = false;
            generation = _slotGenerations[slotIndex];
            _activeLeaseCount++;
            basePtr = _basePtr;
        }

        if (clearBlock)
        {
            GetBlockSpanUnchecked(basePtr, slotIndex).Clear();
            lock (_gate)
            {
                _slotInUse[slotIndex] = true;
            }
        }

        lease = new SlabLease(this, slotIndex, generation);
        return true;
    }

    /// <summary>
    /// Rents a fixed-size off-heap block as a zero-pinning <see cref="IMemoryOwner{T}"/> suitable for
    /// async <see cref="Memory{T}"/> APIs (<c>Stream.ReadAsync</c>, <c>Socket.ReceiveAsync</c>,
    /// <c>System.IO.Pipelines</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Backing <see cref="MemoryManager{T}"/> instances are pooled one per slab slot so steady-state
    /// rentals allocate zero managed bytes after warmup and <see cref="Memory{T}.Pin"/> never creates
    /// a GC <see cref="GCHandle"/>.
    /// </para>
    /// <para>
    /// As with <see cref="MemoryPool{T}"/>, callers must not retain or re-dispose the returned
    /// <see cref="IMemoryOwner{T}"/> (or any <see cref="Memory{T}"/> obtained from it) after calling
    /// <see cref="IDisposable.Dispose"/>; once the slot is recycled, a retained <see cref="IMemoryOwner{T}"/>
    /// or <see cref="Memory{T}"/> aliases the subsequent rental. For compile-time copy prevention
    /// (<c>FE0205</c>) and generation-checked handle disposal, prefer <see cref="Rent"/> with
    /// <see cref="SlabLease.Span"/> or <see cref="SlabLease.Memory"/>.
    /// </para>
    /// </remarks>
    /// <param name="clearBlock">Whether to zero-fill the block before returning it (defaults to <see langword="false"/>).</param>
    /// <returns>An <see cref="IMemoryOwner{T}"/> over the rented off-heap block that must be disposed.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the pool has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown if all blocks are currently checked out or pinned.</exception>
    [MustUse("Bind the rented IMemoryOwner<byte> to a 'using' declaration so the off-heap block is returned to its NativeSlabPool.")]
    public IMemoryOwner<byte> RentMemory(bool clearBlock = false)
    {
        if (!TryRentMemory(out IMemoryOwner<byte>? owner, clearBlock))
        {
            throw new InvalidOperationException($"NativeSlabPool exhausted: all {_blockCount} blocks ({_blockSize} bytes each) are currently checked out or pinned.");
        }

        return owner;
    }

    /// <summary>
    /// Attempts to rent a fixed-size off-heap block as a zero-pinning <see cref="IMemoryOwner{T}"/>
    /// without throwing when exhausted.
    /// </summary>
    /// <param name="owner">When this method returns <see langword="true"/>, the rented <see cref="IMemoryOwner{T}"/>; otherwise <see langword="null"/>.</param>
    /// <param name="clearBlock">Whether to zero-fill the block before returning it (defaults to <see langword="false"/>).</param>
    /// <returns><see langword="true"/> if a block was available; <see langword="false"/> if the pool is exhausted.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the pool has been disposed.</exception>
    [MustUse("Check whether TryRentMemory succeeded and dispose the IMemoryOwner<byte> if rented.")]
    public bool TryRentMemory([NotNullWhen(true)] out IMemoryOwner<byte>? owner, bool clearBlock = false)
    {
        int slotIndex;
        nint basePtr;
        NativeSlabMemoryManager manager;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_freeCount == 0)
            {
                owner = null;
                return false;
            }

            slotIndex = _freeStack[_freeCount - 1];
            manager = _managers[slotIndex] ??= new NativeSlabMemoryManager(this, slotIndex);
            _freeCount--;
            _slotInUse[slotIndex] = !clearBlock;
            _slotOwnedByMemoryOwner[slotIndex] = !clearBlock;
            _activeLeaseCount++;
            basePtr = _basePtr;
        }

        if (clearBlock)
        {
            GetBlockSpanUnchecked(basePtr, slotIndex).Clear();
            lock (_gate)
            {
                _slotInUse[slotIndex] = true;
                _slotOwnedByMemoryOwner[slotIndex] = true;
            }
        }

        owner = manager;
        return true;
    }

    /// <summary>
    /// Creates a <see cref="MemoryPool{T}"/> adapter backed by this <see cref="NativeSlabPool"/> for
    /// seamless integration with <c>System.IO.Pipelines</c> and other BCL APIs.
    /// </summary>
    /// <param name="ownsPool">
    /// Whether disposing the returned <see cref="MemoryPool{T}"/> also disposes this
    /// <see cref="NativeSlabPool"/> (defaults to <see langword="false"/>).
    /// </param>
    /// <returns>A <see cref="MemoryPool{T}"/> whose <see cref="MemoryPool{T}.MaxBufferSize"/> equals <see cref="BlockSize"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this pool has already been disposed.</exception>
    [MustUse("Dispose the MemoryPool<byte> adapter when finished.")]
    public MemoryPool<byte> AsMemoryPool(bool ownsPool = false)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return new NativeSlabMemoryPoolAdapter(this, ownsPool);
    }

    /// <summary>
    /// Marks this pool as disposed so no further rentals succeed, and frees the underlying native slab
    /// immediately if no leases or pins are active—or automatically once the final active
    /// <see cref="SlabLease"/>, <see cref="IMemoryOwner{T}"/>, and pinned <see cref="MemoryHandle"/>
    /// are disposed. Subsequent calls are safe no-ops.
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
            if (_activeLeaseCount == 0 && _totalPinCount == 0)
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

    internal bool IsLeaseValid(int slotIndex, ulong generation)
    {
        lock (_gate)
        {
            return IsLeaseLiveLocked(slotIndex, generation);
        }
    }

    internal Span<byte> GetLeaseSpan(int slotIndex, ulong generation)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsLeaseLiveLocked(slotIndex, generation), typeof(SlabLease));
            basePtr = _basePtr;
        }

        return GetBlockSpanUnchecked(basePtr, slotIndex);
    }

    internal Memory<byte> GetLeaseMemory(int slotIndex, ulong generation)
    {
        NativeSlabMemoryManager manager;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsLeaseLiveLocked(slotIndex, generation), typeof(SlabLease));
            manager = _managers[slotIndex] ??= new NativeSlabMemoryManager(this, slotIndex);
        }

        return manager.CreateBlockMemory();
    }

    internal void EnsureSlotLiveForMemory(int slotIndex)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsSlotLiveLocked(slotIndex), typeof(NativeSlabMemoryManager));
        }
    }

    internal Span<byte> GetSlotSpanForMemory(int slotIndex)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsSlotLiveLocked(slotIndex), typeof(NativeSlabMemoryManager));
            basePtr = _basePtr;
        }

        return GetBlockSpanUnchecked(basePtr, slotIndex);
    }

    internal MemoryHandle PinSlot(int slotIndex, int elementIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _blockSize);

        nint basePtr;
        NativeSlabPinToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!IsSlotLiveLocked(slotIndex), typeof(NativeSlabMemoryManager));

            if (_slotPinCounts[slotIndex] == int.MaxValue || _totalPinCount == int.MaxValue)
            {
                throw new InvalidOperationException("Maximum concurrent pin count reached for this NativeSlabPool.");
            }

            token = AcquirePinTokenLocked(slotIndex);
            _slotPinCounts[slotIndex]++;
            _totalPinCount++;
            basePtr = _basePtr;
        }

        nuint offset = ComputeBlockOffset(slotIndex, elementIndex);

        // SAFETY: Slot was verified live under _gate and _slotPinCounts[slotIndex] > 0 prevents recycling or freeing the native slab until token.Unpin() runs.
        unsafe
        {
            return new MemoryHandle((byte*)basePtr + offset, handle: default, pinnable: token);
        }
    }

    internal void UnpinToken(int slotIndex, NativeSlabPinToken token)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0 || slotIndex >= _blockCount || !token.IsActive || _slotPinCounts[slotIndex] == 0)
            {
                return;
            }

            token.IsActive = false;
            token.NextFree = _slotPinTokenHeads[slotIndex];
            _slotPinTokenHeads[slotIndex] = token;

            _slotPinCounts[slotIndex]--;
            _totalPinCount--;

            if (_slotPinCounts[slotIndex] == 0 && !_slotInUse[slotIndex])
            {
                RecycleOrDetachSlotLocked(slotIndex, out ptrToFree);
            }
        }

        FreeNativeMemory(ptrToFree);
    }

    internal void Return(int slotIndex, ulong generation)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0
                || slotIndex >= _blockCount
                || !_slotInUse[slotIndex]
                || _slotOwnedByMemoryOwner[slotIndex]
                || _slotGenerations[slotIndex] != generation)
            {
                return;
            }

            ReleaseSlotLocked(slotIndex, out ptrToFree);
        }

        FreeNativeMemory(ptrToFree);
    }

    internal void ReturnMemoryOwner(int slotIndex)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (slotIndex < 0
                || slotIndex >= _blockCount
                || !_slotInUse[slotIndex]
                || !_slotOwnedByMemoryOwner[slotIndex])
            {
                return;
            }

            ReleaseSlotLocked(slotIndex, out ptrToFree);
        }

        FreeNativeMemory(ptrToFree);
    }

    private bool IsSlotLiveLocked(int slotIndex)
    {
        return _basePtr != 0
            && slotIndex >= 0
            && slotIndex < _blockCount
            && _slotInUse[slotIndex];
    }

    private bool IsLeaseLiveLocked(int slotIndex, ulong generation)
    {
        return IsSlotLiveLocked(slotIndex)
            && _slotGenerations[slotIndex] == generation;
    }

    private NativeSlabPinToken AcquirePinTokenLocked(int slotIndex)
    {
        NativeSlabPinToken? head = _slotPinTokenHeads[slotIndex];
        if (head is not null)
        {
            _slotPinTokenHeads[slotIndex] = head.NextFree;
            head.NextFree = null;
            head.IsActive = true;
            return head;
        }

        return new NativeSlabPinToken(this, slotIndex) { IsActive = true };
    }

    private void ReleaseSlotLocked(int slotIndex, out nint ptrToFree)
    {
        ptrToFree = 0;
        _slotInUse[slotIndex] = false;
        _slotOwnedByMemoryOwner[slotIndex] = false;
        _slotGenerations[slotIndex] = checked(_slotGenerations[slotIndex] + 1);
        _activeLeaseCount--;

        if (_slotPinCounts[slotIndex] > 0)
        {
            return;
        }

        RecycleOrDetachSlotLocked(slotIndex, out ptrToFree);
    }

    private void RecycleOrDetachSlotLocked(int slotIndex, out nint ptrToFree)
    {
        ptrToFree = 0;
        if (_disposed)
        {
            if (_activeLeaseCount == 0 && _totalPinCount == 0)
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

    private nuint ComputeBlockOffset(int slotIndex, int elementIndex = 0)
    {
        return checked(((nuint)slotIndex * _blockStride) + (nuint)elementIndex);
    }

    private Span<byte> GetBlockSpanUnchecked(nint basePtr, int slotIndex)
    {
        nuint offset = ComputeBlockOffset(slotIndex);

        // SAFETY: Caller verified slot ownership or holds _activeLeaseCount > 0, preventing native memory from being freed.
        unsafe
        {
            return new Span<byte>((byte*)basePtr + offset, _blockSize);
        }
    }

    /// <summary>Finalizer ensuring unmanaged slab memory is freed if the pool is abandoned without disposal.</summary>
    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeSlabPool()
    {
        FreeNativeMemory(Interlocked.Exchange(ref _basePtr, 0));
    }

    private nint DetachNativeMemoryLocked()
    {
        for (int i = 0; i < _blockCount; i++)
        {
            _slotGenerations[i] = checked(_slotGenerations[i] + 1);
        }

        return Interlocked.Exchange(ref _basePtr, 0);
    }

    private static void FreeNativeMemory(nint ptr)
    {
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated by NativeMemory.AlignedAlloc and detached once _activeLeaseCount and _totalPinCount reached 0.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
    }
}
