using System.Buffers;

namespace Ferrous.Guard;

/// <summary>
/// <see cref="MemoryPool{T}"/> adapter over a <see cref="NativeSlabPool"/> so off-heap slab blocks
/// plug directly into <c>System.IO.Pipelines</c>, <c>Stream</c>, and <c>Socket</c> APIs with zero
/// GC pinning and zero steady-state allocations.
/// </summary>
internal sealed class NativeSlabMemoryPoolAdapter : MemoryPool<byte>
{
    private readonly Lock _gate = new();
    private readonly NativeSlabPool _pool;
    private readonly bool _ownsPool;
    private bool _disposed;

    internal NativeSlabMemoryPoolAdapter(NativeSlabPool pool, bool ownsPool)
    {
        _pool = pool;
        _ownsPool = ownsPool;
    }

    public override int MaxBufferSize => _pool.BlockSize;

    public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
    {
        if (minBufferSize != -1 && (minBufferSize < 0 || minBufferSize > _pool.BlockSize))
        {
            throw new ArgumentOutOfRangeException(
                nameof(minBufferSize),
                minBufferSize,
                $"Requested buffer size must be -1 or between 0 and MaxBufferSize ({_pool.BlockSize}).");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _pool.RentMemory();
        }
    }

    protected override void Dispose(bool disposing)
    {
        bool shouldDisposePool;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldDisposePool = disposing && _ownsPool;
        }

        if (shouldDisposePool)
        {
            _pool.Dispose();
        }
    }
}
