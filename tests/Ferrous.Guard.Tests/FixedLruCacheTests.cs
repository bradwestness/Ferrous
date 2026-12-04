using Ferrous.Guard;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class FixedLruCacheTests
{
    private sealed class ConstantHashComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj) => 7;
    }

    [Fact]
    public void ExactLruOrder_TryGetPromotes_TryPeekAndContainsDoNot()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedLruCache<int, string>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedLruCache<int, string>(-3));

        var cache = new FixedLruCache<int, string>(capacity: 3);
        Assert.Equal(3, cache.Capacity);
        Assert.Equal(0, cache.Count);

        Assert.False(cache.Set(1, "one", out _, out _));
        Assert.False(cache.Set(2, "two", out _, out _));
        Assert.False(cache.Set(3, "three", out _, out _));
        Assert.Equal(3, cache.Count);

        // Peek key 1 must NOT promote it; key 1 stays LRU
        Assert.True(cache.TryPeek(1, out string? peeked));
        Assert.Equal("one", peeked);
        Assert.True(cache.ContainsKey(1));
        Assert.False(cache.TryPeek(999, out _));

        // Promote key 1 via TryGet -> now LRU is key 2
        Assert.True(cache.TryGet(1, out string? got1));
        Assert.Equal("one", got1);

        // Update existing key 2 -> moves key 2 to MRU, LRU is now key 3
        Assert.False(cache.Set(2, "two-v2", out _, out _));

        // Insert key 4 -> MUST evict key 3
        Assert.True(cache.Set(4, "four", out int evictedKey, out string? evictedVal));
        Assert.Equal(3, evictedKey);
        Assert.Equal("three", evictedVal);
        Assert.False(cache.ContainsKey(3));
        Assert.Equal(3, cache.Count);

        // Verify remaining keys
        Assert.True(cache.TryGet(1, out string? v1) && v1 == "one");
        Assert.True(cache.TryGet(2, out string? v2) && v2 == "two-v2");
        Assert.True(cache.TryGet(4, out string? v4) && v4 == "four");
        Assert.False(cache.TryGet(3, out _));
    }

    [Fact]
    public void CapacityOne_UpdateRemoveEvict_HandlesHeadEqualsTail()
    {
        var cache = new FixedLruCache<int, int>(capacity: 1);
        cache.Set(10, 100);
        Assert.True(cache.TryGet(10, out int v) && v == 100);

        // Update in place
        Assert.False(cache.Set(10, 101, out _, out _));
        Assert.True(cache.TryGet(10, out v) && v == 101);

        // Evict single entry
        Assert.True(cache.Set(20, 200, out int ek, out int ev));
        Assert.Equal(10, ek);
        Assert.Equal(101, ev);
        Assert.Equal(1, cache.Count);

        // Remove single entry then re-insert using freelist
        Assert.True(cache.TryRemove(20, out int removed) && removed == 200);
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryRemove(20, out _));

        Assert.False(cache.Set(30, 300, out _, out _));
        Assert.True(cache.TryGet(30, out v) && v == 300);
    }

    [Fact]
    public void HeavyHashCollisions_RemoveHeadMiddleTailAndClear()
    {
        var cache = new FixedLruCache<int, int>(capacity: 5, comparer: new ConstantHashComparer());
        for (int i = 1; i <= 5; i++)
        {
            cache.Set(i, i * 10);
        }

        // Remove middle, head, and tail of the single colliding bucket chain
        Assert.True(cache.TryRemove(3, out int r3) && r3 == 30);
        Assert.True(cache.TryRemove(5, out int r5) && r5 == 50);
        Assert.True(cache.TryRemove(1, out int r1) && r1 == 10);
        Assert.Equal(2, cache.Count);

        Assert.True(cache.TryGet(2, out int v2) && v2 == 20);
        Assert.True(cache.TryGet(4, out int v4) && v4 == 40);
        Assert.False(cache.ContainsKey(1));
        Assert.False(cache.ContainsKey(3));
        Assert.False(cache.ContainsKey(5));

        // Refill past capacity to exercise freelist + collision eviction
        for (int i = 10; i < 20; i++)
        {
            cache.Set(i, i * 10);
        }

        Assert.Equal(5, cache.Count);
        for (int i = 15; i < 20; i++)
        {
            Assert.True(cache.TryGet(i, out int vi) && vi == i * 10);
        }

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(19, out _));
        cache.Clear(); // idempotent on empty
    }

    [Fact]
    public void SteadyStateOperations_AllocateZeroManagedBytes()
    {
        var cache = new FixedLruCache<int, long>(capacity: 64);
        int key = 0;

        AllocAssert.PerOperation(
            () =>
            {
                int k = key++;
                _ = cache.Set(k, k * 2L, out _, out _);
                _ = cache.TryGet(k, out _);
                if ((k & 7) == 0)
                {
                    _ = cache.TryRemove(k, out _);
                }
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 128);
    }

    [Fact]
    public void ThreadConfined_CaptureAcrossTaskRun_ReportsFE0500()
    {
        const string code = """
            using System.Threading.Tasks;
            using Ferrous.Guard;

            public static class Demo
            {
                public static Task Bad()
                {
                    var cache = new FixedLruCache<int, int>(8);
                    return Task.Run(() => cache.Set(1, 2)); // FE0500
                }
            }
            """;

        CompileAssert.Fails(code, FerrousDiagnostics.ThreadConfinedCapture);
    }

    [Fact]
    public void NullKeyThrows_AndReentrantClearInComparerTerminatesSafely()
    {
        var strCache = new FixedLruCache<string, int>(capacity: 4);
        Assert.Throws<ArgumentNullException>(() => strCache.Set(null!, 1));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryGet(null!, out _));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryPeek(null!, out _));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.ContainsKey(null!));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryRemove(null!, out _));

        // Re-entrant Clear() inside custom IEqualityComparer.Equals must terminate cleanly instead of looping on slot 0
        FixedLruCache<int, int>? cache = null;
        cache = new FixedLruCache<int, int>(capacity: 4, comparer: new ClearingComparer(() => cache!.Clear()));
        cache.Set(1, 10);
        cache.Set(2, 20);
        Assert.False(cache.ContainsKey(99));
        Assert.Equal(0, cache.Count);
    }

    private sealed class ClearingComparer(Action onEquals) : IEqualityComparer<int>
    {
        public bool Equals(int x, int y)
        {
            onEquals();
            return false;
        }

        public int GetHashCode(int obj) => 0;
    }
}
