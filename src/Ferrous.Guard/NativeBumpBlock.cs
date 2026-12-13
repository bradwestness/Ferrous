using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// Owns a single <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> block and its bump cursor
/// for <see cref="NativeArena"/>, isolating unsafe allocation/freeing and safety-net finalization.
/// </summary>
internal sealed class NativeBumpBlock : IDisposable
{
    private nint _basePtr;
    private readonly nuint _capacity;
    private readonly nuint _alignment;
    private nuint _offset;

    public NativeBumpBlock(nuint capacity, nuint alignment)
    {
        if (capacity == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Arena capacity must be greater than zero.");
        }

        if (alignment == 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        _capacity = capacity;
        _alignment = alignment;

        // SAFETY: capacity > 0 and alignment is a positive power of two; pointer is owned by this block and freed exactly once in Free().
        unsafe
        {
            _basePtr = (nint)NativeMemory.AlignedAlloc(capacity, alignment);
        }
    }

    public nint BasePointer => _basePtr;

    public nuint Capacity => _capacity;

    public nuint Alignment => _alignment;

    public nuint Offset => _offset;

    public nuint BytesRemaining => _basePtr == 0 ? 0 : _capacity - _offset;

    public bool TryReserve(nuint size, nuint alignment, out nuint alignedOffset)
    {
        nuint mask = alignment - 1;
        if (_offset > nuint.MaxValue - mask)
        {
            alignedOffset = 0;
            return false;
        }

        alignedOffset = (_offset + mask) & ~mask;
        if (alignedOffset > _capacity || size > _capacity - alignedOffset)
        {
            alignedOffset = 0;
            return false;
        }

        _offset = alignedOffset + size;
        return true;
    }

    public void ClearRange(nuint offset, nuint byteLength)
    {
        if (byteLength == 0)
        {
            return;
        }

        // SAFETY: Callers pass [offset, offset + byteLength) already verified within [0, _capacity) while block is live.
        unsafe
        {
            NativeMemory.Clear((byte*)_basePtr + offset, byteLength);
        }

        GC.KeepAlive(this);
    }

    public void Reset(bool clearMemory)
    {
        if (clearMemory && _offset > 0)
        {
            ClearRange(0, _offset);
        }

        _offset = 0;
    }

    [SuppressMessage("Faultline", "FL0006", Justification = "Safety-net unmanaged memory cleanup only when Dispose() was omitted; deterministic paths call Dispose() and GC.SuppressFinalize(this).")]
    ~NativeBumpBlock()
    {
        Free();
    }

    public void Dispose()
    {
        _offset = 0;
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        nint ptr = Interlocked.Exchange(ref _basePtr, 0);
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated with NativeMemory.AlignedAlloc and is freed exactly once via atomic exchange.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
    }
}
