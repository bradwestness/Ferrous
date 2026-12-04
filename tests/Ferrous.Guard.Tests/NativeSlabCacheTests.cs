using System.Diagnostics.CodeAnalysis;
using Ferrous.Guard;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class NativeSlabCacheTests
{
    [Fact]
    public void PutGetPinClockEvictionCopyOnWriteAndClear()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabCache<int>(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabCache<int>(64, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabCache<int>(64, 4, alignment: 3));

        using var cache = new NativeSlabCache<int>(blockSize: 64, blockCount: 2, alignment: 64);
        Assert.Equal(64, cache.BlockSize);
        Assert.Equal(2, cache.Capacity);
        Assert.Equal((nuint)64, cache.Alignment);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.ActivePins);
        Assert.False(cache.IsDisposed);

        // Payload exceeding BlockSize throws
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.Set(1, new byte[65]));

        byte[] p1 = new byte[16];
        p1.AsSpan().Fill(0x11);
        byte[] p2 = new byte[24];
        p2.AsSpan().Fill(0x22);
        byte[] p3 = new byte[32];
        p3.AsSpan().Fill(0x33);

        cache.Set(1, p1);
        cache.Set(2, p2);
        Assert.Equal(2, cache.Count);
        Assert.True(cache.ContainsKey(1));
        Assert.False(cache.ContainsKey(99));

        // Pin key 1 -> key 1 MUST NOT be evicted when inserting key 3!
        using (SlabCachePin pin1 = GetRequired(cache, 1))
        {
            Assert.True(pin1.IsValid);
            Assert.Equal(16, pin1.Length);
            Assert.Equal(1, cache.ActivePins);
            Assert.Equal(2, pin1.AsSpan<ulong>().Length);

            Assert.True(cache.TrySet(3, p3, out bool evicted, out int evictedKey));
            Assert.True(evicted);
            Assert.Equal(2, evictedKey); // Unpinned key 2 evicted; pinned key 1 survived!
            Assert.All(pin1.Span.ToArray(), static b => Assert.Equal((byte)0x11, b));

            // Pin key 3 too -> now ALL 2 blocks are pinned; inserting key 4 must fail cleanly!
            using SlabCachePin pin3 = GetRequired(cache, 3);
            Assert.Equal(2, cache.ActivePins);
            Assert.False(cache.TrySet(4, p2));
            Assert.Throws<InvalidOperationException>(() => cache.Set(4, p2));
        }

        Assert.Equal(0, cache.ActivePins);

        // Copy-on-write update while pinned: old pin sees old snapshot; new pin sees new snapshot!
        using (SlabCachePin oldPin = GetRequired(cache, 1))
        {
            byte[] p1New = new byte[8];
            p1New.AsSpan().Fill(0x99);
            // Key 3 is unpinned so it can be evicted for the copy-on-write slot of key 1
            Assert.True(cache.TrySet(1, p1New));

            // Old pin STILL sees 16 bytes of 0x11 (zero tear / zero overwrite!)
            Assert.Equal(16, oldPin.Length);
            Assert.All(oldPin.Span.ToArray(), static b => Assert.Equal((byte)0x11, b));

            // New lookup sees 8 bytes of 0x99
            using SlabCachePin newPin = GetRequired(cache, 1);
            Assert.Equal(8, newPin.Length);
            Assert.All(newPin.Span.ToArray(), static b => Assert.Equal((byte)0x99, b));
        }

        // Remove & Clear
        Assert.True(cache.Remove(1));
        Assert.False(cache.Remove(1));
        Assert.Equal(0, cache.Count);

        cache.Set(10, p1);
        cache.Clear();
        Assert.Equal(0, cache.Count);
        cache.Clear(); // idempotent
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing runtime per-pin bitmask protection against stale copied SlabCachePin disposal.")]
    public void StaleCopiedPinDoubleDispose_DoesNotUnpinSiblingReader()
    {
        using var cache = new NativeSlabCache<int>(blockSize: 32, blockCount: 1);
        cache.Set(1, [1, 2, 3, 4]);

        SlabCachePin reader1 = GetRequired(cache, 1);
        SlabCachePin staleCopyOfReader1 = reader1;
        using SlabCachePin reader2 = GetRequired(cache, 1);
        Assert.Equal(2, cache.ActivePins);

        // Reader 1 disposes normally -> 1 pin (reader2) remains
        reader1.Dispose();
        Assert.Equal(1, cache.ActivePins);
        Assert.False(reader1.IsValid);
        Assert.False(staleCopyOfReader1.IsValid);
        Assert.Throws<ObjectDisposedException>(() => _ = staleCopyOfReader1.Span);

        // Stale copy of reader1 is disposed again -> bitmask rejects double-unpin!
        staleCopyOfReader1.Dispose();
        Assert.Equal(1, cache.ActivePins);
        Assert.True(reader2.IsValid);

        // Because reader2 is STILL pinned, inserting key 2 MUST fail (block cannot be evicted!)
        Assert.False(cache.TrySet(2, [9, 9, 9, 9]));
        Assert.Equal([1, 2, 3, 4], reader2.Span.ToArray());

        // Reader 3 joins while reader2 is still active -> staleCopyOfReader1 must NEVER collide with reader3!
        using (SlabCachePin reader3 = GetRequired(cache, 1))
        {
            Assert.Equal(2, cache.ActivePins);
            staleCopyOfReader1.Dispose();
            Assert.Equal(2, cache.ActivePins);
            Assert.True(reader3.IsValid);
            Assert.Equal([1, 2, 3, 4], reader3.Span.ToArray());
        }

        // Drain PinCount to 0, then acquire reader4 on the same resident block -> staleCopyOfReader1
        // from the earlier epoch must STILL fail to unpin reader4!
        reader2.Dispose();
        Assert.Equal(0, cache.ActivePins);

        using SlabCachePin reader4 = GetRequired(cache, 1);
        Assert.Equal(1, cache.ActivePins);
        staleCopyOfReader1.Dispose();
        Assert.Equal(1, cache.ActivePins);
        Assert.True(reader4.IsValid);
        Assert.Equal([1, 2, 3, 4], reader4.Span.ToArray());
    }

    [Fact]
    public void DisposeWhilePinned_DefersNativeFreeUntilFinalPinDisposes()
    {
        var cache = new NativeSlabCache<int>(blockSize: 32, blockCount: 2);
        cache.Set(1, [0xAA, 0xBB, 0xCC, 0xDD]);
        SlabCachePin pin = GetRequired(cache, 1);

        cache.Dispose();
        cache.Dispose(); // idempotent
        Assert.True(cache.IsDisposed);
        Assert.Equal(1, cache.ActivePins);

        Assert.Throws<ObjectDisposedException>(() => _ = cache.TryGet(1, out _));
        Assert.Throws<ObjectDisposedException>(() => cache.Set(2, [1]));
        Assert.Throws<ObjectDisposedException>(() => cache.ContainsKey(1));
        Assert.Throws<ObjectDisposedException>(() => cache.Remove(1));
        Assert.Throws<ObjectDisposedException>(() => cache.Clear());

        // Active pin remains valid and readable until disposed (no native UAF!)
        Assert.True(pin.IsValid);
        Assert.Equal([0xAA, 0xBB, 0xCC, 0xDD], pin.Span.ToArray());

        pin.Dispose();
        Assert.Equal(0, cache.ActivePins);
        Assert.False(pin.IsValid);
        Assert.Equal(0, pin.Length);
    }

    [Fact]
    public void SteadyStateGetPinSetEvict_AllocatesZeroManagedBytes()
    {
        using var cache = new NativeSlabCache<int>(blockSize: 64, blockCount: 16);
        byte[] buf = new byte[32];
        buf.AsSpan().Fill(0x55);
        int key = 0;

        AllocAssert.PerOperation(
            () =>
            {
                int k = key++;
                cache.Set(k, buf);
                if (cache.TryGet(k, out SlabCachePin pin))
                {
                    using (pin)
                    {
                        if (pin.Span[0] != 0x55)
                        {
                            throw new InvalidOperationException("Corrupted byte");
                        }
                    }
                }
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 32);
    }

    [Fact]
    public void SlabCachePin_CopyByValue_IsCaughtAtCompileTimeByFE0205()
    {
        const string code = """
            using Ferrous.Guard;

            public static class Demo
            {
                public static void Bad(NativeSlabCache<int> cache)
                {
                    if (cache.TryGet(1, out SlabCachePin a))
                    {
                        using (a)
                        {
                            SlabCachePin b = a; // FE0205
                            _ = b.Length;
                        }
                    }
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.GuardStructCopied);
    }

    [Fact]
    public void CopyOnWrite_AfterClockEvictionShiftsProbeCluster_RelocatesSlotCleanly()
    {
        // Regression test for CRITICAL stale existingPos after CLOCK eviction backward-shift:
        // blockCount = 2 => _index.Length = 4, mask = 3. Keys 4 and 0 both hash to bucket 0.
        using var cache = new NativeSlabCache<int>(blockSize: 16, blockCount: 2);
        cache.Set(4, [0x11, 0x11]); // slot 0 at index[0]
        cache.Set(0, [0x22, 0x22]); // slot 1 at index[1] (colliding cluster)

        // Pin key 0 (slot 1), leaving key 4 (slot 0) unpinned
        SlabCachePin oldPin = GetRequired(cache, 0);

        // COW update on key 0 must evict key 4 (slot 0), backward-shifting key 0 from index[1] -> index[0],
        // and still locate & remove key 0's old slot cleanly before populating the new slot.
        Assert.True(cache.TrySet(0, [0x33, 0x33], out bool evicted, out int evictedKey));
        Assert.True(evicted);
        Assert.Equal(4, evictedKey);
        Assert.Equal(1, cache.Count);
        Assert.False(cache.ContainsKey(4));

        // Old pin keeps its snapshot [0x22, 0x22] intact; new TryGet reads [0x33, 0x33]
        Assert.Equal((byte)0x22, oldPin.Span[0]);
        using (SlabCachePin newPin = GetRequired(cache, 0))
        {
            Assert.Equal((byte)0x33, newPin.Span[0]);
        }

        oldPin.Dispose();
        Assert.Equal(0, cache.ActivePins);

        // Both slots must be healthy and reusable with no ghost entries
        cache.Set(8, [0x44]);
        Assert.Equal(2, cache.Count);
        using SlabCachePin pin0 = GetRequired(cache, 0);
        using SlabCachePin pin8 = GetRequired(cache, 8);
        Assert.Equal((byte)0x33, pin0.Span[0]);
        Assert.Equal((byte)0x44, pin8.Span[0]);
    }

    [Fact]
    public void ClockEviction_NonReflexiveKey_AndMaxBlockCountGuard()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSlabCache<int>(16, (1 << 29) + 1));

        // Non-reflexive key comparer (like raw float/double == on NaN) must still evict cleanly by slot identity
        using var cache = new NativeSlabCache<int>(blockSize: 8, blockCount: 2, comparer: new NonReflexiveComparer());
        for (int i = 0; i < 16; i++)
        {
            cache.Set(i, [(byte)i]);
        }

        Assert.Equal(2, cache.Count);
    }

    private sealed class NonReflexiveComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => false;

        public int GetHashCode(int obj) => obj;
    }

    private static SlabCachePin GetRequired(NativeSlabCache<int> cache, int key)
    {
        Assert.True(cache.TryGet(key, out SlabCachePin pin));
        return pin;
    }
}
