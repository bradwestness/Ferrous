using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Ferrous.Guard;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class NativeAllocatorsTests
{
    private struct ListNode
    {
        public long Key;
        public ArenaRef<ListNode> Next;
    }

    [Fact]
    public void NativeArena_TypedAllocationsSlicesIntrusiveListAndGenerationalReset()
    {
        using var arena = new NativeArena(capacity: 4096, alignment: 64);
        Assert.Equal((nuint)4096, arena.Capacity);
        Assert.Equal((nuint)64, arena.Alignment);
        Assert.Equal(1UL, arena.Generation);
        Assert.False(arena.IsDisposed);

        // Build an intrusive linked list entirely off-heap using ArenaRef<ListNode>
        ArenaRef<ListNode> head = default;
        Assert.True(head.IsNull);
        Assert.False(arena.IsValid(head));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetRef(head));

        for (int i = 1; i <= 10; i++)
        {
            ArenaRef<ListNode> nodeRef = arena.Allocate(new ListNode { Key = i * 10L, Next = head });
            Assert.False(nodeRef.IsNull);
            Assert.True(arena.IsValid(nodeRef));
            head = nodeRef;
        }

        // Verify values via GetReadOnlyRef & GetRef
        long sum = 0;
        ArenaRef<ListNode> cur = head;
        while (!cur.IsNull)
        {
            ref readonly ListNode node = ref arena.GetReadOnlyRef(cur);
            sum += node.Key;
            cur = node.Next;
        }

        Assert.Equal(550L, sum);

        // Mutate in place via GetRef
        arena.GetRef(head).Key = 999L;
        Assert.Equal(999L, arena.GetReadOnlyRef(head).Key);

        // Byte slices with alignment & zero-initialization
        ArenaSlice slice = arena.AllocateBytes(length: 32, alignment: 16, zeroMemory: true);
        Assert.False(slice.IsNull);
        Assert.False(slice.IsEmpty);
        Assert.Equal(32, slice.Length);
        Assert.Equal((nuint)0, slice.Offset % 16);
        Assert.True(arena.IsValid(slice));

        Span<byte> span = arena.GetSpan(slice);
        Assert.All(span.ToArray(), static b => Assert.Equal((byte)0, b));
        span.Fill(0xAB);
        Assert.Equal((byte)0xAB, arena.GetReadOnlySpan(slice)[31]);

        // Handle value equality
        ArenaRef<ListNode> headCopy = head;
        Assert.Equal(head, headCopy);
        Assert.True(head == headCopy);
        Assert.False(head != headCopy);
        Assert.Equal(head.GetHashCode(), headCopy.GetHashCode());
        Assert.True(head.Equals((object)headCopy));

        ArenaSlice sliceCopy = slice;
        Assert.Equal(slice, sliceCopy);
        Assert.True(slice == sliceCopy);
        Assert.False(slice != sliceCopy);
        Assert.Equal(slice.GetHashCode(), sliceCopy.GetHashCode());
        Assert.True(slice.Equals((object)sliceCopy));

        // Reset bumps generation and invalidates all previous handles in O(1)
        arena.Reset(clearMemory: true);
        Assert.Equal(2UL, arena.Generation);
        Assert.Equal((nuint)0, arena.BytesUsed);
        Assert.Equal((nuint)4096, arena.BytesRemaining);
        Assert.False(arena.IsValid(head));
        Assert.False(arena.IsValid(slice));

        Assert.Throws<InvalidOperationException>(() => _ = arena.GetRef(head));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetSpan(slice));

        // Fresh allocations in generation 2 work cleanly
        ArenaRef<int> fresh = arena.Allocate<int>();
        Assert.Equal(0, arena.GetRef(fresh));
        arena.GetRef(fresh) = 12345;
        Assert.Equal(12345, arena.GetRef(fresh));

        // Dispose invalidates handles and is idempotent
        arena.Dispose();
        arena.Dispose();
        Assert.True(arena.IsDisposed);
        Assert.Equal((nuint)0, arena.BytesRemaining);
        Assert.False(arena.IsValid(fresh));
        Assert.Throws<ObjectDisposedException>(() => _ = arena.GetRef(fresh));
        Assert.Throws<ObjectDisposedException>(() => _ = arena.Allocate<int>());
        Assert.Throws<ObjectDisposedException>(() => arena.Reset());
    }

    [Fact]
    public void NativeArena_ExhaustionBoundsAndArgumentValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArena(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArena((nuint)0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArena(64, alignment: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArena((nuint)64, alignment: 0));

        using var arena = new NativeArena(capacity: 32, alignment: 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.AllocateBytes(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.AllocateBytes(8, alignment: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.AllocateBytes(8, alignment: 32));

        Assert.True(arena.TryAllocateBytes(28, out ArenaSlice s1, alignment: 8));
        Assert.False(arena.TryAllocateBytes(16, out ArenaSlice s2, alignment: 8));
        Assert.True(s2.IsNull);
        Assert.Throws<InvalidOperationException>(() => arena.AllocateBytes(16));

        Assert.False(arena.TryAllocate<long>(out ArenaRef<long> failedRef));
        Assert.True(failedRef.IsNull);
        Assert.Throws<InvalidOperationException>(() => arena.Allocate<long>());
        Assert.Throws<InvalidOperationException>(() => arena.Allocate(42L));

        // Zero-length slice succeeds
        ArenaSlice empty = arena.AllocateBytes(0, alignment: 1);
        Assert.True(empty.IsEmpty);
        Assert.True(arena.IsValid(empty));
        Assert.Equal(0, arena.GetSpan(empty).Length);
        _ = s1;
    }

    [Fact]
    public void NativeArena_CrossArenaHandleAndSlice_AreRejectedWithInvalidOperationException()
    {
        using var arenaA = new NativeArena(capacity: 256);
        using var arenaB = new NativeArena(capacity: 256);
        using var arenaC = new NativeArena(capacity: 256);

        Assert.NotEqual(arenaA.ArenaId, arenaB.ArenaId);
        Assert.NotEqual(arenaB.ArenaId, arenaC.ArenaId);

        ArenaRef<int> refA = arenaA.Allocate(111);
        ArenaRef<int> refB = arenaB.Allocate(222);
        ArenaSlice sliceB = arenaB.AllocateBytes(16, alignment: 8, zeroMemory: true);
        ArenaSlice sliceC = arenaC.AllocateBytes(16, alignment: 8, zeroMemory: true);
        arenaC.GetSpan(sliceC).Fill(0xCC);

        // Same generation (1) and same offset (0), yet handles must NOT be equal or cross-resolvable
        Assert.NotEqual(refA, refB);
        Assert.Equal(111, arenaA.GetRef(refA));
        Assert.Equal(222, arenaB.GetRef(refB));

        Assert.False(arenaB.IsValid(refA));
        Assert.False(arenaA.IsValid(refB));
        Assert.False(arenaC.IsValid(sliceB));
        Assert.False(arenaB.IsValid(sliceC));

        InvalidOperationException refEx = Assert.Throws<InvalidOperationException>(() => _ = arenaB.GetRef(refA));
        Assert.Contains("Cross-arena", refEx.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => _ = arenaB.GetReadOnlyRef(refA));

        InvalidOperationException sliceEx = Assert.Throws<InvalidOperationException>(() => _ = arenaC.GetSpan(sliceB));
        Assert.Contains("Cross-arena", sliceEx.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => _ = arenaC.GetReadOnlySpan(sliceB));
    }

    [Fact]
    public void NativeArena_SteadyStateBumpAndReset_IsZeroManagedAlloc()
    {
        using var arena = new NativeArena(capacity: 4096);
        AllocAssert.Zero(() =>
        {
            ArenaRef<long> r = arena.Allocate(42L);
            ArenaSlice s = arena.AllocateBytes(64, alignment: 8);
            ArenaSpan<int> typed = arena.AllocateSpan<int>(16, zeroMemory: true);
            arena.GetSpan(s)[0] = (byte)arena.GetRef(r);
            arena.GetSpan(typed)[0] = 99;
            arena.Reset();
        }, warmupIterations: 4);
    }

    [StructLayout(LayoutKind.Auto)]
    private struct AutoAlignedPair
    {
        public byte Tag;
        public long Value;
    }

    [Fact]
    public void NativeArena_ArenaSpan_TypedAllocationsSubSlicesElementAtAndGenerationalReset()
    {
        using var arena = new NativeArena(capacity: 4096, alignment: 64);

        ArenaSpan<int> nullSpan = default;
        Assert.True(nullSpan.IsNull);
        Assert.True(nullSpan.IsEmpty);
        Assert.False(arena.IsValid(nullSpan));
        Assert.Equal(default, nullSpan.Slice(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = nullSpan.Slice(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = nullSpan.ElementAt(0));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetSpan(nullSpan));

        // Zero-initialized typed span
        ArenaSpan<long> longs = arena.AllocateSpan<long>(8, zeroMemory: true);
        Assert.False(longs.IsNull);
        Assert.False(longs.IsEmpty);
        Assert.Equal(8, longs.Length);
        Assert.Equal((nuint)0, longs.Offset % 8);
        Assert.True(arena.IsValid(longs));

        Span<long> writable = arena.GetSpan(longs);
        Assert.All(writable.ToArray(), static v => Assert.Equal(0L, v));
        for (int i = 0; i < writable.Length; i++)
        {
            writable[i] = (i + 1) * 100L;
        }

        // O(1) generational sub-slicing and ElementAt -> ArenaRef<T>
        ArenaSpan<long> tail = longs.Slice(3);
        Assert.Equal(5, tail.Length);
        Assert.True(arena.IsValid(tail));
        Assert.Equal([400L, 500L, 600L, 700L, 800L], arena.GetReadOnlySpan(tail).ToArray());

        ArenaSpan<long> mid = longs.Slice(2, 3);
        Assert.Equal([300L, 400L, 500L], arena.GetReadOnlySpan(mid).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.Slice(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.Slice(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.Slice(6, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.Slice(0, -1));

        ArenaRef<long> elemRef = longs.ElementAt(4);
        Assert.True(arena.IsValid(elemRef));
        Assert.Equal(500L, arena.GetRef(elemRef));
        arena.GetRef(elemRef) = 555L;
        Assert.Equal(555L, arena.GetReadOnlySpan(longs)[4]);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.ElementAt(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = longs.ElementAt(8));

        // Copy-from-ReadOnlySpan overload (including self-copying from the same arena)
        ArenaSpan<long> copy = arena.AllocateSpan(arena.GetReadOnlySpan(mid));
        Assert.Equal([300L, 400L, 555L], arena.GetReadOnlySpan(copy).ToArray());

        // Auto-layout struct alignment check
        _ = arena.Allocate((byte)1);
        ArenaSpan<AutoAlignedPair> pairs = arena.AllocateSpan<AutoAlignedPair>(4, zeroMemory: true);
        Assert.Equal((nuint)0, pairs.Offset % 8);
        arena.GetSpan(pairs)[2] = new AutoAlignedPair { Tag = 7, Value = 123456789L };
        Assert.Equal(123456789L, arena.GetReadOnlySpan(pairs)[2].Value);

        // Empty span
        ArenaSpan<int> empty = arena.AllocateSpan<int>(0);
        Assert.False(empty.IsNull);
        Assert.True(empty.IsEmpty);
        Assert.True(arena.IsValid(empty));
        Assert.Equal(0, arena.GetSpan(empty).Length);

        // Value equality
        ArenaSpan<long> longsCopy = longs;
        Assert.Equal(longs, longsCopy);
        Assert.True(longs == longsCopy);
        Assert.False(longs != longsCopy);
        Assert.Equal(longs.GetHashCode(), longsCopy.GetHashCode());
        Assert.True(longs.Equals((object)longsCopy));

        // Cross-arena isolation
        using var otherArena = new NativeArena(capacity: 256);
        Assert.False(otherArena.IsValid(longs));
        Assert.Throws<InvalidOperationException>(() => _ = otherArena.GetSpan(longs));
        Assert.Throws<InvalidOperationException>(() => _ = otherArena.GetReadOnlySpan(longs));

        // Reset invalidates parent span, sub-slices, and ElementAt refs in O(1)
        arena.Reset(clearMemory: true);
        Assert.False(arena.IsValid(longs));
        Assert.False(arena.IsValid(mid));
        Assert.False(arena.IsValid(elemRef));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetSpan(longs));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetSpan(mid));
        Assert.Throws<InvalidOperationException>(() => _ = arena.GetRef(elemRef));

        // Exhaustion, negative length, and overflow checks
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.AllocateSpan<int>(-1));
        Assert.False(arena.TryAllocateSpan<long>(int.MaxValue, out ArenaSpan<long> overflowSpan));
        Assert.True(overflowSpan.IsNull);
        Assert.Throws<InvalidOperationException>(() => arena.AllocateSpan<long>(10_000));
        Assert.Throws<InvalidOperationException>(() => arena.AllocateSpan<byte>(new byte[5000]));

        // Base alignment smaller than element alignment throws InvalidOperationException
        using var byteAlignedArena = new NativeArena(capacity: 64, alignment: 1);
        Assert.Throws<InvalidOperationException>(() => byteAlignedArena.AllocateSpan<long>(2));
    }

    [Fact]
    public void NativeArena_UnreferencedAllocationsAndClears_SurviveConcurrentFinalization()
    {
        ReadOnlySpan<long> payload = [11L, 22L, 33L, 44L, 55L, 66L, 77L, 88L];

        for (int i = 0; i < 64; i++)
        {
            ArenaRef<long> r1 = AllocateZeroedFromTransientArena();
            ArenaRef<long> r2 = AllocateValueFromTransientArena(i);
            ArenaSpan<long> s1 = AllocateZeroedSpanFromTransientArena();
            ArenaSpan<long> s2 = AllocateCopiedSpanFromTransientArena(payload);

            Assert.False(r1.IsNull);
            Assert.False(r2.IsNull);
            Assert.Equal(16, s1.Length);
            Assert.Equal(payload.Length, s2.Length);

            if ((i & 7) == 7)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        static ArenaRef<long> AllocateZeroedFromTransientArena()
        {
            var arena = new NativeArena(capacity: 256);
            Assert.True(arena.TryAllocate<long>(out ArenaRef<long> handle));
            return handle;
        }

        static ArenaRef<long> AllocateValueFromTransientArena(long value)
        {
            var arena = new NativeArena(capacity: 256);
            Assert.True(arena.TryAllocate(value, out ArenaRef<long> handle));
            return handle;
        }

        static ArenaSpan<long> AllocateZeroedSpanFromTransientArena()
        {
            var arena = new NativeArena(capacity: 512);
            Assert.True(arena.TryAllocateSpan<long>(16, out ArenaSpan<long> span, zeroMemory: true));
            return span;
        }

        static ArenaSpan<long> AllocateCopiedSpanFromTransientArena(ReadOnlySpan<long> data)
        {
            var arena = new NativeArena(capacity: 512);
            Assert.True(arena.TryAllocateSpan(data, out ArenaSpan<long> span));
            return span;
        }
    }

    [Fact]
    public void NativeSlabPool_RentExhaustionClearTypedSpanAndZeroAlloc()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabPool(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabPool(64, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabPool(64, 4, alignment: 3));

        using var pool = new NativeSlabPool(blockSize: 128, blockCount: 2, alignment: 64);
        Assert.Equal(128, pool.BlockSize);
        Assert.Equal(2, pool.TotalBlocks);
        Assert.Equal((nuint)64, pool.Alignment);
        Assert.Equal(2, pool.AvailableBlocks);
        Assert.Equal(0, pool.ActiveLeases);
        Assert.False(pool.IsDisposed);

        using SlabLease l1 = pool.Rent(clearBlock: true);
        using SlabLease l2 = pool.Rent();
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.Equal(2, pool.ActiveLeases);
        Assert.True(l1.IsValid);
        Assert.Equal(128, l1.Length);

        // Pool exhausted
        Assert.False(pool.TryRent(out SlabLease exhausted));
        Assert.False(exhausted.IsValid);
        Assert.Equal(0, exhausted.Length);
        Assert.Throws<ObjectDisposedException>(() => _ = exhausted.Span);
        Assert.Throws<InvalidOperationException>(() => _ = pool.Rent());

        // Typed span access & Clear()
        Span<ulong> longs = l1.AsSpan<ulong>();
        Assert.Equal(16, longs.Length);
        longs[0] = 0xDEADBEEFCAFEBABEUL;
        Assert.Equal(0xDEADBEEFCAFEBABEUL, l1.AsSpan<ulong>()[0]);
        l1.Clear();
        Assert.Equal(0UL, l1.AsSpan<ulong>()[0]);
        Assert.Equal((byte)0, l1.ReadOnlySpan[0]);

        l1.Dispose();
        l2.Dispose();
        Assert.Equal(2, pool.AvailableBlocks);
        Assert.Equal(0, pool.ActiveLeases);

        // Zero managed allocation in steady-state rent/write/return loop
        AllocAssert.Zero(() =>
        {
            using SlabLease lease = pool.Rent();
            lease.Span[0] = 7;
        }, warmupIterations: 4);
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing runtime defense against a copied SlabLease.")]
    public void NativeSlabPool_StaleCopiedLeaseDispose_CannotReleaseAnotherHoldersBlock()
    {
        using var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);

        SlabLease original = pool.Rent();
        SlabLease staleCopy = original;

        original.Span.Fill(0x11);
        original.Dispose();
        Assert.False(original.IsValid);
        Assert.False(staleCopy.IsValid);
        Assert.Equal(1, pool.AvailableBlocks);
        Assert.Equal(0, pool.ActiveLeases);

        // Re-rent the exact same slot to a new holder
        using SlabLease newHolder = pool.Rent();
        newHolder.Span.Fill(0x77);
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.Equal(1, pool.ActiveLeases);

        // Stale copy tries to read and dispose — must throw on read and be a complete no-op on dispose!
        Assert.Throws<ObjectDisposedException>(() => _ = staleCopy.Span);
        staleCopy.Dispose();

        // New holder must still own the slot intact
        Assert.True(newHolder.IsValid);
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.Equal(1, pool.ActiveLeases);
        Assert.All(newHolder.ReadOnlySpan.ToArray(), static b => Assert.Equal((byte)0x77, b));
    }

    [Fact]
    public void NativeSlabPool_DisposeWhileLeasesActive_DefersNativeFreeUntilLastLeaseDisposes()
    {
        var pool = new NativeSlabPool(blockSize: 64, blockCount: 2);
        SlabLease l1 = pool.Rent();
        SlabLease l2 = pool.Rent();
        l1.Span.Fill(0xAA);
        l2.Span.Fill(0xBB);

        // Dispose pool while both leases are checked out
        pool.Dispose();
        pool.Dispose(); // idempotent
        Assert.True(pool.IsDisposed);
        Assert.Equal(0, pool.AvailableBlocks);
        Assert.Equal(2, pool.ActiveLeases);

        // New rentals must immediately reject with ObjectDisposedException
        Assert.Throws<ObjectDisposedException>(() => _ = pool.Rent());
        Assert.Throws<ObjectDisposedException>(() => _ = pool.TryRent(out _));

        // Existing leases remain safe to read/write until disposed (no native UAF!)
        Assert.True(l1.IsValid);
        Assert.True(l2.IsValid);
        Assert.Equal((byte)0xAA, l1.ReadOnlySpan[63]);
        Assert.Equal((byte)0xBB, l2.ReadOnlySpan[63]);

        l1.Dispose();
        Assert.Equal(1, pool.ActiveLeases);
        Assert.True(l2.IsValid);
        Assert.Equal((byte)0xBB, l2.ReadOnlySpan[0]);

        // Final lease disposal triggers deferred NativeMemory.AlignedFree
        l2.Dispose();
        Assert.Equal(0, pool.ActiveLeases);
        Assert.False(l2.IsValid);
    }

    [Fact]
    public void SlabLease_CopyByValue_IsCaughtAtCompileTimeByFE0205()
    {
        const string code = """
            using Ferrous.Guard;

            public static class Demo
            {
                public static void Bad(NativeSlabPool pool)
                {
                    using SlabLease a = pool.Rent();
                    SlabLease b = a; // FE0205
                    _ = b.Length;
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.GuardStructCopied);
    }

    [Fact]
    public void NativeArena_RejectsTypeAlignmentExceedingBaseAlignment_AndHandlesExplicitStructSize()
    {
        using var unalignedArena = new NativeArena(capacity: 64, alignment: 1);
        _ = unalignedArena.Allocate((byte)1);
        Assert.Throws<InvalidOperationException>(() => _ = unalignedArena.Allocate(42L));

        using var alignedArena = new NativeArena(capacity: 128, alignment: 64);
        _ = alignedArena.Allocate((byte)1);
        ArenaRef<ExplicitNineByteStruct> r = alignedArena.Allocate(new ExplicitNineByteStruct { Value = 0x123456789ABCDEF0L, Tag = 0x5A });
        Assert.Equal((nuint)0, r.Offset % 8);
        Assert.Equal(0x123456789ABCDEF0L, alignedArena.GetReadOnlyRef(r).Value);
        Assert.Equal((byte)0x5A, alignedArena.GetReadOnlyRef(r).Tag);

        // LayoutKind.Auto structs (including ValueTuple<long, byte>) must still receive 8-byte alignment
        ArenaRef<(long, byte)> tupleRef = alignedArena.Allocate((0x0102030405060708L, (byte)0x77));
        Assert.Equal((nuint)0, tupleRef.Offset % 8);
        Assert.Throws<InvalidOperationException>(() => _ = unalignedArena.Allocate((42L, (byte)7)));

        // Zero-length AllocateBytes does not waste alignment padding or fail spuriously when near capacity
        using var tightArena = new NativeArena(capacity: 12, alignment: 64);
        _ = tightArena.AllocateBytes(9, alignment: 1);
        ArenaSlice emptySlice = tightArena.AllocateBytes(0, alignment: 8);
        Assert.Equal(0, emptySlice.Length);
        Assert.Equal((nuint)9, tightArena.BytesUsed);
        Assert.True(tightArena.GetSpan(emptySlice).IsEmpty);

        // Parameterless Allocate<T>() zeroes inter-field padding bytes too (not just fields)
        using var dirtyArena = new NativeArena(capacity: 64, alignment: 64);
        ArenaSlice dirt = dirtyArena.AllocateBytes(64, alignment: 64);
        dirtyArena.GetSpan(dirt).Fill(0xFF);
        dirtyArena.Reset(clearMemory: false);
        ArenaRef<PaddedStruct> zeroed = dirtyArena.Allocate<PaddedStruct>();
        ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref dirtyArena.GetRef(zeroed), 1));
        Assert.All(raw.ToArray(), static b => Assert.Equal((byte)0, b));
    }

    private struct PaddedStruct(byte a, long b)
    {
        public byte A = a;
        public long B = b;
    }

    [StructLayout(LayoutKind.Explicit, Size = 9)]
    private struct ExplicitNineByteStruct
    {
        [FieldOffset(0)]
        public long Value;

        [FieldOffset(8)]
        public byte Tag;
    }
}
