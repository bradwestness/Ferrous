using Ferrous.Concurrency;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrentClockCacheTests
{
    private sealed class ConstantHashComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj) => 42;
    }

    private readonly struct WidePayload(long a, long b, long c, long d)
    {
        public readonly long A = a;
        public readonly long B = b;
        public readonly long C = c;
        public readonly long D = d;
    }

    [Fact]
    public void ConstructorValidation_AndAutoShardScaling()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentClockCache<int, int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentClockCache<int, int>(16, shardCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentClockCache<int, int>(16, shardCount: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentClockCache<int, int>(4, shardCount: 8));

        Assert.Equal(1, new ConcurrentClockCache<int, int>(8).ShardCount);
        Assert.Equal(4, new ConcurrentClockCache<int, int>(32).ShardCount);
        Assert.Equal(8, new ConcurrentClockCache<int, int>(128).ShardCount);
        Assert.Equal(16, new ConcurrentClockCache<int, int>(512).ShardCount);
    }

    [Fact]
    public void ClockSecondChanceEviction_AndBackwardShiftDeletionUnderCollisions()
    {
        var cache = new ConcurrentClockCache<int, string>(capacity: 4, shardCount: 1, comparer: new ConstantHashComparer());
        Assert.Equal(4, cache.Capacity);
        Assert.Equal(0, cache.Count);

        for (int i = 1; i <= 4; i++)
        {
            Assert.False(cache.Set(i, $"v{i}", out _, out _));
        }

        Assert.Equal(4, cache.Count);

        // Update existing key in place (no eviction)
        Assert.False(cache.Set(2, "v2-updated", out _, out _));
        Assert.True(cache.TryPeek(2, out string? p2) && p2 == "v2-updated");
        Assert.True(cache.ContainsKey(2));
        Assert.False(cache.TryPeek(999, out _));

        // Eviction happens cleanly when inserting key 5
        Assert.True(cache.Set(5, "v5", out int ek, out string? ev));
        Assert.NotEqual(5, ek);
        Assert.NotNull(ev);
        Assert.Equal(4, cache.Count);
        Assert.False(cache.ContainsKey(ek));
        Assert.True(cache.TryGet(5, out string? v5) && v5 == "v5");

        // Remove middle colliding entry and verify every remaining colliding entry is still reachable (backward shift!)
        int[] surviving = Enumerable.Range(1, 5).Where(k => k != ek).ToArray();
        Assert.Equal(4, surviving.Length);

        int toRemove = surviving[1];
        Assert.True(cache.TryRemove(toRemove, out string? remVal));
        Assert.NotNull(remVal);
        Assert.False(cache.TryRemove(toRemove, out _));
        Assert.Equal(3, cache.Count);

        foreach (int k in surviving.Where(x => x != toRemove))
        {
            Assert.True(cache.TryGet(k, out _), $"Colliding key {k} became unreachable after backward-shift deletion!");
        }

        cache.Clear();
        Assert.Equal(0, cache.Count);
        cache.Clear(); // idempotent
    }

    [Fact]
    public void SteadyStateReadsAndEvictions_AllocateZeroManagedBytes()
    {
        var cache = new ConcurrentClockCache<int, long>(capacity: 64, shardCount: 4);
        int key = 0;

        AllocAssert.PerOperation(
            () =>
            {
                int k = key++;
                _ = cache.Set(k, k * 3L, out _, out _);
                _ = cache.TryGet(k, out _);
                _ = cache.TryPeek(k - 1, out _);
                if ((k & 15) == 0)
                {
                    _ = cache.TryRemove(k, out _);
                }
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 128);
    }

    [Fact]
    public async Task MultiThreadedConcurrentWritersAndLockFreeReaders_NeverObserveTornStruct()
    {
        var cache = new ConcurrentClockCache<int, WidePayload>(capacity: 32, shardCount: 4);
        using var cts = new CancellationTokenSource();
        int tornCount = 0;
        int wrongKeyCount = 0;

        Task[] writers = Enumerable.Range(0, 4).Select(w => Task.Factory.StartNew(() =>
        {
            for (int iter = 1; iter <= 2000; iter++)
            {
                int key = ((w * 17) + iter) & 63;
                long tag = (key * 1_000_000L) + iter;
                cache.Set(key, new WidePayload(tag, tag, tag, tag));
                if ((iter & 31) == 0)
                {
                    _ = cache.TryRemove(key ^ 1, out _);
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        Task[] readers = Enumerable.Range(0, 4).Select(r => Task.Factory.StartNew(() =>
        {
            int step = r;
            while (!cts.IsCancellationRequested)
            {
                int key = step++ & 63;
                if (cache.TryGet(key, out WidePayload p))
                {
                    if (p.A != p.B || p.B != p.C || p.C != p.D)
                    {
                        Interlocked.Increment(ref tornCount);
                    }

                    if (p.A / 1_000_000L != key)
                    {
                        Interlocked.Increment(ref wrongKeyCount);
                    }
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        await Task.WhenAll(writers);
        await cts.CancelAsync();
        await Task.WhenAll(readers);

        Assert.Equal(0, Volatile.Read(ref tornCount));
        Assert.Equal(0, Volatile.Read(ref wrongKeyCount));
        Assert.InRange(cache.Count, 0, cache.Capacity);
    }

    [Fact]
    public void NullKeysThrow_AndShardCapacityUpperBoundIsEnforced()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentClockCache<int, int>(capacity: (1 << 29) + 1, shardCount: 1));

        var strCache = new ConcurrentClockCache<string, int>(capacity: 8, shardCount: 2);
        Assert.Throws<ArgumentNullException>(() => strCache.Set(null!, 1));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryGet(null!, out _));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryPeek(null!, out _));
        Assert.Throws<ArgumentNullException>(() => _ = strCache.TryRemove(null!, out _));
    }
}
