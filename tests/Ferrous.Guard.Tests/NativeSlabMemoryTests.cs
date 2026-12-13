using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Ferrous.Guard;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class NativeSlabMemoryTests
{
    [Fact]
    public void NativeSlabPool_RentMemory_LifecycleClearExhaustionAndZeroAlloc()
    {
        using var pool = new NativeSlabPool(blockSize: 128, blockCount: 2, alignment: 64);

        using IMemoryOwner<byte> o1 = pool.RentMemory(clearBlock: true);
        using IMemoryOwner<byte> o2 = pool.RentMemory();
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.Equal(2, pool.ActiveLeases);
        Assert.Equal(0, pool.ActivePins);
        Assert.Equal(128, o1.Memory.Length);
        Assert.False(MemoryMarshal.TryGetArray<byte>(o1.Memory, out _));

        // Exhausted
        Assert.False(pool.TryRentMemory(out IMemoryOwner<byte>? exhausted));
        Assert.Null(exhausted);
        Assert.Throws<InvalidOperationException>(() => _ = pool.RentMemory());

        // Write and verify zero-fill
        Assert.All(o1.Memory.Span.ToArray(), static b => Assert.Equal((byte)0, b));
        o1.Memory.Span.Fill(0x42);
        o2.Memory.Span.Fill(0x99);
        Assert.Equal((byte)0x42, o1.Memory.Span[127]);
        Assert.Equal((byte)0x99, o2.Memory.Span[0]);

        Memory<byte> retained = o1.Memory;
        o1.Dispose();
        o1.Dispose(); // idempotent while unrented
        Assert.Equal(1, pool.AvailableBlocks);
        Assert.Equal(1, pool.ActiveLeases);
        Assert.Throws<ObjectDisposedException>(() => _ = o1.Memory);
        Assert.Throws<ObjectDisposedException>(() => _ = retained.Span);
        Assert.Throws<ObjectDisposedException>(() => _ = retained.Pin());

        o2.Dispose();
        Assert.Equal(2, pool.AvailableBlocks);
        Assert.Equal(0, pool.ActiveLeases);

        // Zero managed allocations in steady-state RentMemory + Memory + Pin + Dispose loop
        AllocAssert.Zero(() =>
        {
            using IMemoryOwner<byte> owner = pool.RentMemory();
            Memory<byte> mem = owner.Memory;
            mem.Span[0] = 0x55;
            using MemoryHandle handle = mem.Pin();
            Assert.True(HasNonNullPointer(handle));
        }, warmupIterations: 4);
    }

    [Fact]
    public void NativeSlabPool_Pin_AlignmentSliceEndAndBoundsChecks()
    {
        using var pool = new NativeSlabPool(blockSize: 128, blockCount: 1, alignment: 64);
        using IMemoryOwner<byte> owner = pool.RentMemory(clearBlock: true);
        Memory<byte> mem = owner.Memory;
        mem.Span[0] = 0x11;
        mem.Span[16] = 0xAB;
        mem.Span[127] = 0xCD;

        using (MemoryHandle baseHandle = mem.Pin())
        {
            Assert.Equal(1, pool.ActivePins);
            AssertAlignedAndReadable(baseHandle, pool.Alignment, expectedByte: 0x11);

            using MemoryHandle sliceHandle = mem.Slice(16, 32).Pin();
            Assert.Equal(2, pool.ActivePins);
            AssertPointerOffsetAndByte(baseHandle, sliceHandle, expectedOffset: 16, expectedByte: 0xAB);

            // Empty tail slice at elementIndex == BlockSize is valid per Memory<T>.Pin contract
            using MemoryHandle endHandle = mem.Slice(128, 0).Pin();
            Assert.Equal(3, pool.ActivePins);
            AssertPointerOffset(baseHandle, endHandle, expectedOffset: 128);
        }

        Assert.Equal(0, pool.ActivePins);

        // Bounds check direct MemoryManager.Pin calls
        Assert.True(MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(mem, out MemoryManager<byte>? mgr));
        Assert.NotNull(mgr);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = mgr.Pin(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = mgr.Pin(129));
    }

    [Fact]
    public void NativeSlabPool_DisposeOwnerWhilePinned_QuarantinesSlotUntilUnpinned()
    {
        using var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);
        IMemoryOwner<byte> owner = pool.RentMemory();
        Memory<byte> mem = owner.Memory;
        mem.Span.Fill(0x7E);

        MemoryHandle h1 = mem.Pin();
        MemoryHandle h2 = mem.Slice(32, 32).Pin();
        Assert.Equal(1, pool.ActiveLeases);
        Assert.Equal(2, pool.ActivePins);
        Assert.Equal(0, pool.AvailableBlocks);

        // Dispose owner while two pins remain active -> slot is quarantined, not recycled
        owner.Dispose();
        Assert.Equal(0, pool.ActiveLeases);
        Assert.Equal(2, pool.ActivePins);
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.False(pool.TryRent(out _));
        Assert.False(pool.TryRentMemory(out _));

        // New accesses through disposed owner/memory must fail immediately
        Assert.Throws<ObjectDisposedException>(() => _ = owner.Memory);
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Span);
        Assert.Throws<ObjectDisposedException>(() => _ = mem.Pin());

        // Existing pinned native pointers remain completely valid and uncorrupted
        AssertByteAtPointer(h1, 0x7E);
        AssertByteAtPointer(h2, 0x7E);

        h1.Dispose();
        Assert.Equal(1, pool.ActivePins);
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.False(pool.TryRentMemory(out _));

        h2.Dispose();
        Assert.Equal(0, pool.ActivePins);
        Assert.Equal(1, pool.AvailableBlocks);

        // Slot is now cleanly recyclable
        using SlabLease recycled = pool.Rent();
        Assert.True(recycled.IsValid);
    }

    [Fact]
    public void NativeSlabPool_DisposePoolWhileQuarantinedPinned_DefersNativeFreeUntilFinalUnpin()
    {
        var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);
        SlabLease lease = pool.Rent();
        lease.Span.Fill(0x5C);
        MemoryHandle pin = lease.Memory.Pin();

        // Dispose lease first -> ActiveLeases == 0, ActivePins == 1 (quarantined)
        lease.Dispose();
        Assert.Equal(0, pool.ActiveLeases);
        Assert.Equal(1, pool.ActivePins);
        Assert.Equal(0, pool.AvailableBlocks);

        // Dispose pool while quarantined pin is still active -> native memory MUST remain live
        pool.Dispose();
        Assert.True(pool.IsDisposed);
        Assert.Equal(1, pool.ActivePins);
        Assert.Throws<ObjectDisposedException>(() => _ = pool.RentMemory());
        Assert.Throws<ObjectDisposedException>(() => _ = pool.TryRentMemory(out _));
        Assert.Throws<ObjectDisposedException>(() => _ = pool.AsMemoryPool());

        // Pinned native bytes remain intact (no native UAF)
        AssertByteAtPointer(pin, 0x5C);

        // Final unpin triggers deferred NativeMemory.AlignedFree
        pin.Dispose();
        Assert.Equal(0, pool.ActivePins);
        Assert.Equal(0, pool.ActiveLeases);
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally verifying stale SlabLease.Memory and cross-mode ownership isolation.")]
    public void NativeSlabPool_SlabLeaseMemory_ZeroAllocAndCrossModeIsolation()
    {
        using var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);

        // Rent via IMemoryOwner<byte>, dispose, then re-rent same slot via SlabLease
        IMemoryOwner<byte> staleOwner = pool.RentMemory();
        staleOwner.Dispose();

        SlabLease lease = pool.Rent();
        SlabLease staleLeaseCopy = lease;
        lease.Span.Fill(0x33);

        // Stale IMemoryOwner.Dispose() MUST NOT release the SlabLease
        staleOwner.Dispose();
        Assert.True(lease.IsValid);
        Assert.Equal(1, pool.ActiveLeases);

        // Casting out the underlying MemoryManager<byte> from lease.Memory and calling Dispose MUST NOT release SlabLease
        Memory<byte> mem = lease.Memory;
        ReadOnlyMemory<byte> roMem = lease.ReadOnlyMemory;
        Assert.Equal((byte)0x33, roMem.Span[0]);
        Assert.True(MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(mem, out MemoryManager<byte>? mgr));
        ((IDisposable)mgr!).Dispose();
        Assert.True(lease.IsValid);
        Assert.Equal(1, pool.ActiveLeases);

        // Over-unpinning a copied MemoryHandle does not underflow ActivePins below 0
        MemoryHandle h = mem.Pin();
        MemoryHandle hCopy = h;
        h.Dispose();
        hCopy.Dispose();
        Assert.Equal(0, pool.ActivePins);

        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = staleLeaseCopy.Memory);
        Assert.Throws<ObjectDisposedException>(() => _ = staleLeaseCopy.ReadOnlyMemory);

        // Zero managed allocations for SlabLease.Memory + Pin steady-state loop
        AllocAssert.Zero(() =>
        {
            using SlabLease l = pool.Rent();
            Memory<byte> m = l.Memory;
            m.Span[0] = 0x19;
            using MemoryHandle pin = m.Pin();
            Assert.True(HasNonNullPointer(pin));
        }, warmupIterations: 4);
    }

    [Fact]
    public void NativeSlabPool_AsMemoryPool_AdapterContractAndOwnershipModes()
    {
        using var pool = new NativeSlabPool(blockSize: 128, blockCount: 2);

        using (MemoryPool<byte> borrowed = pool.AsMemoryPool(ownsPool: false))
        {
            Assert.Equal(128, borrowed.MaxBufferSize);
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = borrowed.Rent(-2));
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = borrowed.Rent(129));

            using (IMemoryOwner<byte> defaultOwner = borrowed.Rent())
            using (IMemoryOwner<byte> exactOwner = borrowed.Rent(128))
            {
                Assert.Equal(128, defaultOwner.Memory.Length);
                Assert.Equal(128, exactOwner.Memory.Length);
                Assert.Equal(0, pool.AvailableBlocks);
            }

            using (IMemoryOwner<byte> zeroOwner = borrowed.Rent(0))
            {
                Assert.Equal(128, zeroOwner.Memory.Length);
            }

            // Zero alloc steady-state through MemoryPool<byte>
            AllocAssert.Zero(() =>
            {
                using IMemoryOwner<byte> o = borrowed.Rent(64);
                o.Memory.Span[0] = 1;
                using MemoryHandle h = o.Memory.Pin();
                Assert.True(HasNonNullPointer(h));
            }, warmupIterations: 4);

            borrowed.Dispose();
            borrowed.Dispose(); // idempotent
            Assert.Throws<ObjectDisposedException>(() => _ = borrowed.Rent());
        }

        // Underlying pool must still be alive when ownsPool == false
        Assert.False(pool.IsDisposed);
        using (SlabLease check = pool.Rent())
        {
            Assert.True(check.IsValid);
        }

        // ownsPool == true disposes the underlying NativeSlabPool
        MemoryPool<byte> owning = pool.AsMemoryPool(ownsPool: true);
        owning.Dispose();
        Assert.True(pool.IsDisposed);
    }

    [Fact]
    public async Task NativeSlabPool_AsyncStreamMemoryRoundTrip()
    {
        using var pool = new NativeSlabPool(blockSize: 64, blockCount: 2);
        using var stream = new MemoryStream();

        using (SlabLease writeLease = pool.Rent())
        {
            for (int i = 0; i < writeLease.Length; i++)
            {
                writeLease.Span[i] = (byte)(i * 3);
            }

            await stream.WriteAsync(writeLease.ReadOnlyMemory);
        }

        stream.Position = 0;

        using IMemoryOwner<byte> readOwner = pool.RentMemory(clearBlock: true);
        int read = await stream.ReadAsync(readOwner.Memory);
        Assert.Equal(64, read);
        for (int i = 0; i < 64; i++)
        {
            Assert.Equal((byte)(i * 3), readOwner.Memory.Span[i]);
        }
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally verifying runtime pin-token defense against copied MemoryHandle disposal.")]
    public void NativeSlabPool_CopiedMemoryHandleAndDirectManagerUnpin_CannotStealActivePin()
    {
        var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);
        IMemoryOwner<byte> owner = pool.RentMemory();
        Memory<byte> mem = owner.Memory;
        mem.Span.Fill(0xE7);

        MemoryHandle h1 = mem.Slice(0, 32).Pin();
        MemoryHandle h2 = mem.Slice(32, 32).Pin();
        MemoryHandle h1Copy = h1;
        Assert.Equal(2, pool.ActivePins);

        // Direct MemoryManager.Unpin() via MemoryMarshal must NOT steal either active pin
        Assert.True(MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(mem, out MemoryManager<byte>? mgr));
        mgr!.Unpin();
        Assert.Equal(2, pool.ActivePins);

        // Quarantine slot and dispose pool while both pins are active
        owner.Dispose();
        pool.Dispose();
        Assert.Equal(0, pool.ActiveLeases);
        Assert.Equal(2, pool.ActivePins);

        // Dispose h1 and its stale copy — h2 MUST remain pinned and native slab MUST stay live!
        h1.Dispose();
        Assert.Equal(1, pool.ActivePins);
        h1Copy.Dispose();
        Assert.Equal(1, pool.ActivePins);
        AssertByteAtPointer(h2, 0xE7);

        h2.Dispose();
        Assert.Equal(0, pool.ActivePins);
    }

    [Fact]
    public void NativeSlabPool_PostPoolDispose_LazyLeaseMemoryAndPin_DeferNativeFree()
    {
        var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);
        SlabLease lease = pool.Rent();
        lease.Span.Fill(0x9A);

        // Dispose pool BEFORE lease.Memory has ever been accessed (lazy manager creation after pool.Dispose)
        pool.Dispose();
        Assert.True(pool.IsDisposed);
        Assert.Equal(1, pool.ActiveLeases);

        Memory<byte> mem = lease.Memory;
        MemoryHandle pin = mem.Pin();
        Assert.Equal(1, pool.ActivePins);

        lease.Dispose();
        Assert.Equal(0, pool.ActiveLeases);
        Assert.Equal(1, pool.ActivePins);
        AssertByteAtPointer(pin, 0x9A);

        pin.Dispose();
        Assert.Equal(0, pool.ActivePins);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeSlabPool_MultiSlotDeferredDispose_BothTeardownOrderingsSafe(bool releaseUnpinnedFirst)
    {
        var pool = new NativeSlabPool(blockSize: 64, blockCount: 2);
        SlabLease activeUnpinned = pool.Rent();
        IMemoryOwner<byte> pinnedOwner = pool.RentMemory();
        activeUnpinned.Span.Fill(0x12);
        pinnedOwner.Memory.Span.Fill(0x34);

        MemoryHandle pin = pinnedOwner.Memory.Pin();
        pinnedOwner.Dispose(); // slot quarantined: ActiveLeases == 1, ActivePins == 1
        pool.Dispose();

        Assert.Equal(1, pool.ActiveLeases);
        Assert.Equal(1, pool.ActivePins);

        if (releaseUnpinnedFirst)
        {
            activeUnpinned.Dispose();
            Assert.Equal(0, pool.ActiveLeases);
            Assert.Equal(1, pool.ActivePins);
            AssertByteAtPointer(pin, 0x34);
            pin.Dispose();
        }
        else
        {
            pin.Dispose();
            Assert.Equal(1, pool.ActiveLeases);
            Assert.Equal(0, pool.ActivePins);
            Assert.Equal((byte)0x12, activeUnpinned.ReadOnlySpan[63]);
            activeUnpinned.Dispose();
        }

        Assert.Equal(0, pool.ActiveLeases);
        Assert.Equal(0, pool.ActivePins);
    }

    [Fact]
    public void NativeSlabPool_NonAlignedBlockSize_MultiBlockStrideAlignmentAndFinalSlotEndPin()
    {
        using var pool = new NativeSlabPool(blockSize: 17, blockCount: 4, alignment: 64);
        var owners = new IMemoryOwner<byte>[4];
        var handles = new MemoryHandle[4];

        try
        {
            var addresses = new nuint[4];
            for (int i = 0; i < 4; i++)
            {
                owners[i] = pool.RentMemory(clearBlock: true);
                owners[i].Memory.Span.Fill((byte)(i + 1));
                handles[i] = owners[i].Memory.Pin();
                addresses[i] = GetPointerAddress(handles[i]);
                Assert.Equal((nuint)0, addresses[i] % 64);
            }

            Array.Sort(addresses);
            for (int i = 1; i < 4; i++)
            {
                Assert.Equal((nuint)64, addresses[i] - addresses[i - 1]);
            }

            // Empty tail slice pin at elementIndex == BlockSize (17) on every slot including the highest-address slot
            for (int i = 0; i < 4; i++)
            {
                using MemoryHandle endPin = owners[i].Memory.Slice(17, 0).Pin();
                AssertPointerOffset(handles[i], endPin, expectedOffset: 17);
            }
        }
        finally
        {
            for (int i = 0; i < 4; i++)
            {
                handles[i].Dispose();
                owners[i]?.Dispose();
            }
        }

        Assert.Equal(0, pool.ActivePins);
        Assert.Equal(4, pool.AvailableBlocks);
    }

    private static nuint GetPointerAddress(in MemoryHandle handle)
    {
        // SAFETY: Caller holds an active MemoryHandle pin over a live slab block.
        unsafe
        {
            return (nuint)handle.Pointer;
        }
    }

    private static bool HasNonNullPointer(in MemoryHandle handle)
    {
        // SAFETY: Only inspects pointer non-nullness while handle is pinned.
        unsafe
        {
            return handle.Pointer is not null;
        }
    }

    private static void AssertAlignedAndReadable(in MemoryHandle handle, nuint alignment, byte expectedByte)
    {
        // SAFETY: Caller holds an active MemoryHandle pin over a live slab block.
        unsafe
        {
            byte* ptr = (byte*)handle.Pointer;
            Assert.True(ptr is not null);
            Assert.Equal((nuint)0, (nuint)ptr % alignment);
            Assert.Equal(expectedByte, ptr[0]);
        }
    }

    private static void AssertPointerOffsetAndByte(in MemoryHandle baseHandle, in MemoryHandle sliceHandle, int expectedOffset, byte expectedByte)
    {
        // SAFETY: Both handles are pinned over the same live slab block.
        unsafe
        {
            byte* basePtr = (byte*)baseHandle.Pointer;
            byte* slicePtr = (byte*)sliceHandle.Pointer;
            Assert.Equal((nint)expectedOffset, slicePtr - basePtr);
            Assert.Equal(expectedByte, slicePtr[0]);
        }
    }

    private static void AssertPointerOffset(in MemoryHandle baseHandle, in MemoryHandle otherHandle, int expectedOffset)
    {
        // SAFETY: Compares pointer offsets within the same live slab block without dereferencing end pointer.
        unsafe
        {
            byte* basePtr = (byte*)baseHandle.Pointer;
            byte* otherPtr = (byte*)otherHandle.Pointer;
            Assert.Equal((nint)expectedOffset, otherPtr - basePtr);
        }
    }

    private static void AssertByteAtPointer(in MemoryHandle handle, byte expectedByte)
    {
        // SAFETY: Caller holds an active MemoryHandle pin preventing slab recycling or freeing.
        unsafe
        {
            Assert.Equal(expectedByte, *(byte*)handle.Pointer);
        }
    }
}
