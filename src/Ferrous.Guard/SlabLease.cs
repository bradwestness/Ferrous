using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A generation-guarded lease over a single fixed-size off-heap block rented from a <see cref="NativeSlabPool"/>.
/// Marked <see cref="MustUseAttribute"/> so Ferrous's <c>FE0205</c> analyzer forbids copying the lease by value
/// and <c>FE0419</c>/<c>FE0434</c> enforce disposal.
/// </summary>
/// <remarks>
/// Even if a caller suppresses <c>FE0205</c> and disposes a stale copy of a <see cref="SlabLease"/> after the
/// slot was already returned and re-rented, the per-slot generation token makes the stale disposal a safe no-op
/// and throws <see cref="ObjectDisposedException"/> on any subsequent <see cref="Span"/> access.
/// </remarks>
[MustUse("Bind SlabLease to a 'using var' declaration so the off-heap block is returned to its NativeSlabPool.")]
public struct SlabLease : IDisposable
{
    private NativeSlabPool? _pool;
    private readonly int _slotIndex;
    private readonly ulong _generation;

    internal SlabLease(NativeSlabPool pool, int slotIndex, ulong generation)
    {
        _pool = pool;
        _slotIndex = slotIndex;
        _generation = generation;
    }

    /// <summary>Gets the logical byte length of the rented slab block, or 0 if this lease is invalid or disposed.</summary>
    public readonly int Length => _pool is { } pool && pool.IsLeaseValid(_slotIndex, _generation) ? pool.BlockSize : 0;

    /// <summary>Gets a value indicating whether this lease still refers to an active rented block.</summary>
    public readonly bool IsValid => _pool is { } pool && pool.IsLeaseValid(_slotIndex, _generation);

    /// <summary>Gets a writable <see cref="Span{T}"/> over the rented off-heap block.</summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="Span{T}"/> after calling <see cref="Dispose"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly Span<byte> Span
    {
        get
        {
            NativeSlabPool? pool = _pool;
            ObjectDisposedException.ThrowIf(pool is null, typeof(SlabLease));
            return pool.GetLeaseSpan(_slotIndex, _generation);
        }
    }

    /// <summary>Gets a <see cref="ReadOnlySpan{T}"/> over the rented off-heap block.</summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="ReadOnlySpan{T}"/> after calling <see cref="Dispose"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly ReadOnlySpan<byte> ReadOnlySpan => Span;

    /// <summary>
    /// Gets a zero-pinning writable <see cref="Memory{T}"/> over the rented off-heap block for async
    /// I/O APIs (<c>Stream.ReadAsync</c>, <c>Socket.ReceiveAsync</c>, <c>System.IO.Pipelines</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Calling <see cref="Memory{T}.Pin"/> on the returned memory never creates a GC
    /// <see cref="GCHandle"/> and keeps the underlying off-heap block quarantined from recycling or
    /// freeing until the <see cref="System.Buffers.MemoryHandle"/> is disposed.
    /// </para>
    /// <para>
    /// Do not retain or access the returned <see cref="Memory{T}"/> after calling <see cref="Dispose"/>
    /// on this lease. Because the backing <see cref="System.Buffers.MemoryManager{T}"/> is pooled one
    /// per slot for zero steady-state allocations (matching <see cref="System.Buffers.MemoryPool{T}"/>),
    /// only <see cref="SlabLease"/> itself is generation-checked across slot reuse; a retained
    /// <see cref="Memory{T}"/> accessed after the slot is recycled would alias the next renter.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly Memory<byte> Memory
    {
        get
        {
            NativeSlabPool? pool = _pool;
            ObjectDisposedException.ThrowIf(pool is null, typeof(SlabLease));
            return pool.GetLeaseMemory(_slotIndex, _generation);
        }
    }

    /// <summary>Gets a zero-pinning <see cref="ReadOnlyMemory{T}"/> over the rented off-heap block.</summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="ReadOnlyMemory{T}"/> after calling <see cref="Dispose"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly ReadOnlyMemory<byte> ReadOnlyMemory => Memory;

    /// <summary>
    /// Reinterprets the rented off-heap block as a typed <see cref="Span{T}"/> of unmanaged values.
    /// </summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <returns>A typed <see cref="Span{T}"/> over the rented block.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly Span<T> AsSpan<T>()
        where T : unmanaged
    {
        // SAFETY: Span is validated live and aligned; MemoryMarshal.Cast checks element size bounds safely.
        return MemoryMarshal.Cast<byte, T>(Span);
    }

    /// <summary>Zero-fills all bytes in the rented slab block.</summary>
    /// <exception cref="ObjectDisposedException">Thrown if this lease has been disposed or its generation is stale.</exception>
    public readonly void Clear()
    {
        Span.Clear();
    }

    /// <summary>
    /// Returns the rented block to its owning <see cref="NativeSlabPool"/> if this lease still holds
    /// the current slot generation. Subsequent or stale-copy calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        NativeSlabPool? pool = _pool;
        _pool = null;
        if (pool is not null)
        {
            pool.Return(_slotIndex, _generation);
        }
    }
}
