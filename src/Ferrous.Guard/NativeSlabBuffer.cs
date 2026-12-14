using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// Owns a single contiguous, cache-line-aligned off-heap byte slab allocated via
/// <see cref="NativeMemory.AlignedAlloc(nuint, nuint)"/> and shared by
/// <see cref="NativeSlabPool"/> and <see cref="NativeSlabCache{TKey}"/>.
/// </summary>
internal struct NativeSlabBuffer
{
    private nint _basePtr;

    public NativeSlabBuffer(int blockSize, int blockCount, int alignment, int? maxBlockCount = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockSize, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockCount, 0);
        if (maxBlockCount.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(blockCount, maxBlockCount.Value);
        }

        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        BlockSize = blockSize;
        BlockCount = blockCount;
        Alignment = checked((nuint)alignment);

        nuint rawBlockSize = checked((nuint)blockSize);
        nuint mask = Alignment - 1;
        BlockStride = checked(rawBlockSize + mask) & ~mask;
        nuint totalBytes = checked(BlockStride * checked((nuint)blockCount));

        // SAFETY: totalBytes > 0 and Alignment is a positive power of two; freed once all active leases/pins finish after Dispose().
        unsafe
        {
            _basePtr = (nint)NativeMemory.AlignedAlloc(totalBytes, Alignment);
        }
    }

    public int BlockSize { get; }

    public int BlockCount { get; }

    public nuint BlockStride { get; }

    public nuint Alignment { get; }

    public readonly nint BasePointer => _basePtr;

    public readonly bool IsLive => _basePtr != 0;

    public readonly nuint ComputeBlockOffset(int slotIndex, int elementIndex = 0)
    {
        return checked(((nuint)slotIndex * BlockStride) + (nuint)elementIndex);
    }

    public readonly Span<byte> GetBlockSpan(nint basePtr, int slotIndex)
    {
        nuint offset = ComputeBlockOffset(slotIndex);

        // SAFETY: Caller verified slot ownership or active lease/pin preventing native memory from being freed.
        unsafe
        {
            return new Span<byte>((byte*)basePtr + offset, BlockSize);
        }
    }

    public readonly ReadOnlySpan<byte> GetBlockReadOnlySpan(nint basePtr, int slotIndex, int payloadLength)
    {
        nuint offset = ComputeBlockOffset(slotIndex);

        // SAFETY: Caller verified pin active under lock; native slab cannot be freed or overwritten while pinned.
        unsafe
        {
            return new ReadOnlySpan<byte>((byte*)basePtr + offset, payloadLength);
        }
    }

    public readonly void WriteSlotBytes(int slotIndex, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        nuint offset = ComputeBlockOffset(slotIndex);

        // SAFETY: Caller verified _basePtr is live, slotIndex is owned/unpinned, and data.Length <= BlockSize.
        unsafe
        {
            data.CopyTo(new Span<byte>((byte*)_basePtr + offset, BlockSize));
        }
    }

    public readonly MemoryHandle CreatePinnedHandle(nint basePtr, int slotIndex, int elementIndex, IPinnable pinnable)
    {
        nuint offset = ComputeBlockOffset(slotIndex, elementIndex);

        // SAFETY: Caller verified slot live and incremented pin count preventing recycling or free until pinnable.Unpin() runs.
        unsafe
        {
            return new MemoryHandle((byte*)basePtr + offset, handle: default, pinnable: pinnable);
        }
    }

    public nint Detach()
    {
        return Interlocked.Exchange(ref _basePtr, 0);
    }

    public static void Free(nint ptr)
    {
        if (ptr != 0)
        {
            // SAFETY: ptr was allocated by NativeMemory.AlignedAlloc and detached only after all leases and pins reached 0.
            unsafe
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }
    }
}
