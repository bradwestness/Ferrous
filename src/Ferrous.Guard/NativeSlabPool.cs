using System.Buffers;
using System.Diagnostics.CodeAnalysis;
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
    private NativeSlabBuffer _buffer;
    private NativeSlabPoolSlots _slots;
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
        _buffer = new NativeSlabBuffer(blockSize, blockCount, alignment);
        _slots = new NativeSlabPoolSlots(blockCount);
    }

    /// <summary>Gets the logical byte size of each block in this pool.</summary>
    public int BlockSize => _buffer.BlockSize;

    /// <summary>Gets the total number of blocks pre-allocated by this pool.</summary>
    public int TotalBlocks => _buffer.BlockCount;

    /// <summary>Gets the per-block memory alignment in bytes.</summary>
    public nuint Alignment => _buffer.Alignment;

    /// <summary>Gets the number of blocks currently available for rent.</summary>
    public int AvailableBlocks
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _slots.FreeCount;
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
                return _slots.ActiveLeaseCount;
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
                return _slots.TotalPinCount;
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
            throw new InvalidOperationException($"NativeSlabPool exhausted: all {_buffer.BlockCount} blocks ({_buffer.BlockSize} bytes each) are currently checked out or pinned.");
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

            if (!_slots.TryRentLeaseSlot(clearBlock, out slotIndex, out generation))
            {
                lease = default;
                return false;
            }

            basePtr = _buffer.BasePointer;
        }

        if (clearBlock)
        {
            _buffer.GetBlockSpan(basePtr, slotIndex).Clear();
            lock (_gate)
            {
                _slots.MarkClearedSlotLive(slotIndex, ownedByMemoryOwner: false);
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
            throw new InvalidOperationException($"NativeSlabPool exhausted: all {_buffer.BlockCount} blocks ({_buffer.BlockSize} bytes each) are currently checked out or pinned.");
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
        NativeSlabMemoryManager? manager;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_slots.TryRentMemorySlot(this, clearBlock, out slotIndex, out manager))
            {
                owner = null;
                return false;
            }

            basePtr = _buffer.BasePointer;
        }

        if (clearBlock)
        {
            _buffer.GetBlockSpan(basePtr, slotIndex).Clear();
            lock (_gate)
            {
                _slots.MarkClearedSlotLive(slotIndex, ownedByMemoryOwner: true);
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
            _slots.ClearFreeList();
            if (!_slots.HasActiveReferences)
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

    internal bool IsLeaseValid(int slotIndex, ulong generation)
    {
        lock (_gate)
        {
            return _slots.IsLeaseLive(_buffer.IsLive, slotIndex, generation);
        }
    }

    internal Span<byte> GetLeaseSpan(int slotIndex, ulong generation)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_slots.IsLeaseLive(_buffer.IsLive, slotIndex, generation), typeof(SlabLease));
            basePtr = _buffer.BasePointer;
        }

        return _buffer.GetBlockSpan(basePtr, slotIndex);
    }

    internal Memory<byte> GetLeaseMemory(int slotIndex, ulong generation)
    {
        NativeSlabMemoryManager manager;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_slots.IsLeaseLive(_buffer.IsLive, slotIndex, generation), typeof(SlabLease));
            manager = _slots.GetOrCreateManager(this, slotIndex);
        }

        return manager.CreateBlockMemory();
    }

    internal void EnsureSlotLiveForMemory(int slotIndex)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_slots.IsSlotLive(_buffer.IsLive, slotIndex), typeof(NativeSlabMemoryManager));
        }
    }

    internal Span<byte> GetSlotSpanForMemory(int slotIndex)
    {
        nint basePtr;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_slots.IsSlotLive(_buffer.IsLive, slotIndex), typeof(NativeSlabMemoryManager));
            basePtr = _buffer.BasePointer;
        }

        return _buffer.GetBlockSpan(basePtr, slotIndex);
    }

    internal MemoryHandle PinSlot(int slotIndex, int elementIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _buffer.BlockSize);

        nint basePtr;
        NativeSlabPinToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_slots.IsSlotLive(_buffer.IsLive, slotIndex), typeof(NativeSlabMemoryManager));
            token = _slots.AcquirePinToken(this, slotIndex);
            basePtr = _buffer.BasePointer;
        }

        return _buffer.CreatePinnedHandle(basePtr, slotIndex, elementIndex, token);
    }

    internal void UnpinToken(int slotIndex, NativeSlabPinToken token)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (_slots.TryUnpinToken(slotIndex, token, out bool readyToRecycle) && readyToRecycle)
            {
                RecycleOrDetachSlotLocked(slotIndex, out ptrToFree);
            }
        }

        NativeSlabBuffer.Free(ptrToFree);
    }

    internal void Return(int slotIndex, ulong generation)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (_slots.TryReleaseLease(slotIndex, generation, out bool readyToRecycle) && readyToRecycle)
            {
                RecycleOrDetachSlotLocked(slotIndex, out ptrToFree);
            }
        }

        NativeSlabBuffer.Free(ptrToFree);
    }

    internal void ReturnMemoryOwner(int slotIndex)
    {
        nint ptrToFree = 0;
        lock (_gate)
        {
            if (_slots.TryReleaseMemoryOwner(slotIndex, out bool readyToRecycle) && readyToRecycle)
            {
                RecycleOrDetachSlotLocked(slotIndex, out ptrToFree);
            }
        }

        NativeSlabBuffer.Free(ptrToFree);
    }

    private void RecycleOrDetachSlotLocked(int slotIndex, out nint ptrToFree)
    {
        ptrToFree = 0;
        if (_disposed)
        {
            if (!_slots.HasActiveReferences)
            {
                ptrToFree = DetachNativeMemoryLocked();
            }
        }
        else
        {
            _slots.ReturnToFreeList(slotIndex);
        }
    }

    /// <summary>Finalizer ensuring unmanaged slab memory is freed if the pool is abandoned without disposal.</summary>
    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeSlabPool()
    {
        NativeSlabBuffer.Free(_buffer.Detach());
    }

    private nint DetachNativeMemoryLocked()
    {
        _slots.BumpAllGenerations();
        return _buffer.Detach();
    }
}
