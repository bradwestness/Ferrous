using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.1 deterministic simulation tests targeting <see cref="ConcurrentClockCache{TKey, TValue}"/>
/// (seqlock tear-free lock-free reads, backward-shift deletion under collisions, CLOCK eviction) and
/// <see cref="FixedLruCache{TKey, TValue}"/> under blanket preemption-point injection and bounded-preemption schedules.
/// </summary>
public sealed class CachesSimTests
{
    private sealed class ConstantHashComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y) => x == y;

        public int GetHashCode(int obj) => 13;
    }

    private readonly struct WideValue(long a, long b, long c, long d)
    {
        public readonly long A = a;
        public readonly long B = b;
        public readonly long C = c;
        public readonly long D = d;
    }

    [Fact]
    public void ConcurrentClockCache_SeqlockTearFreeAndKeyIntegrity_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var cache = new ConcurrentClockCache<int, WideValue>(capacity: 12, shardCount: 4);
                var workers = new Task[6];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int step = 1; step <= 18; step++)
                        {
                            int key = sim.Random.NextInt(0, 20);
                            int op = sim.Random.NextInt(0, 10);

                            if (op < 5)
                            {
                                // Lock-free TryGet / TryPeek
                                bool found = op == 4
                                    ? cache.TryPeek(key, out WideValue val)
                                    : cache.TryGet(key, out val);
                                if (found)
                                {
                                    Assert.Equal(val.A, val.B);
                                    Assert.Equal(val.B, val.C);
                                    Assert.Equal(val.C, val.D);
                                    Assert.Equal(key, (int)(val.A / 100_000L));
                                }
                            }
                            else if (op < 8)
                            {
                                long tag = (key * 100_000L) + (workerId * 1000L) + step;
                                if (cache.Set(key, new WideValue(tag, tag, tag, tag), out int ek, out WideValue ev))
                                {
                                    Assert.Equal(ev.A, ev.B);
                                    Assert.Equal(ev.B, ev.C);
                                    Assert.Equal(ev.C, ev.D);
                                    Assert.Equal(ek, (int)(ev.A / 100_000L));
                                }
                            }
                            else if (op == 8)
                            {
                                if (cache.TryRemove(key, out WideValue rem))
                                {
                                    Assert.Equal(rem.A, rem.B);
                                    Assert.Equal(key, (int)(rem.A / 100_000L));
                                }
                            }
                            else if (step % 9 == 0)
                            {
                                cache.Clear();
                            }

                            if (sim.Random.NextInt(0, 3) == 0)
                            {
                                await sim.YieldAsync();
                            }
                        }
                    });
                }

                await sim.AssertProgressAsync(
                    Task.WhenAll(workers),
                    within: TimeSpan.FromSeconds(5),
                    description: "ConcurrentClockCache concurrent readers and writers must make progress without livelock");

                Assert.InRange(cache.Count, 0, cache.Capacity);
            });
    }

    [Fact]
    public void ConcurrentClockCache_CollisionBackwardShiftAndSeqlock_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var cache = new ConcurrentClockCache<int, WideValue>(
                    capacity: 4,
                    shardCount: 1,
                    comparer: new ConstantHashComparer());

                // Seed 3 colliding entries
                for (int k = 1; k <= 3; k++)
                {
                    long tag = k * 1000L;
                    cache.Set(k, new WideValue(tag, tag, tag, tag));
                }

                // Writer mutates, removes middle colliding key 2, inserts 4 & 5 (evicting)
                Task writer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    _ = cache.TryRemove(2, out _);
                    await sim.YieldAsync();
                    cache.Set(4, new WideValue(4000, 4000, 4000, 4000));
                    cache.Set(5, new WideValue(5000, 5000, 5000, 5000));
                    cache.Set(6, new WideValue(6000, 6000, 6000, 6000));
                });

                // Concurrent lock-free reader probes colliding keys during backward-shift & eviction
                Task reader = sim.Engine.StartHostTask(null, async () =>
                {
                    for (int k = 1; k <= 6; k++)
                    {
                        if (cache.TryGet(k, out WideValue v))
                        {
                            Assert.Equal(v.A, v.B);
                            Assert.Equal(v.B, v.C);
                            Assert.Equal(v.C, v.D);
                            Assert.Equal(k * 1000L, v.A);
                        }

                        await sim.YieldAsync();
                    }
                });

                await Task.WhenAll(writer, reader);

                // Key 6 was just inserted last and must be present and valid
                Assert.True(cache.TryGet(6, out WideValue v6));
                Assert.Equal(6000L, v6.A);
                Assert.InRange(cache.Count, 1, 4);
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = SimConfig.Seeds(64),
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void ConcurrentClockCache_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 7771,
            async sim =>
            {
                var cache = new ConcurrentClockCache<int, int>(capacity: 8, shardCount: 2);
                var trace = new List<string>();
                var traceGate = new Lock();
                var workers = new Task[4];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < 6; i++)
                        {
                            int k = sim.Random.NextInt(0, 12);
                            if (i % 2 == 0)
                            {
                                bool ev = cache.Set(k, (workerId * 100) + i, out int ek, out _);
                                lock (traceGate)
                                {
                                    trace.Add(ev ? $"S{k}:E{ek}" : $"S{k}");
                                }
                            }
                            else
                            {
                                bool hit = cache.TryGet(k, out int val);
                                lock (traceGate)
                                {
                                    trace.Add(hit ? $"G{k}={val}" : $"M{k}");
                                }
                            }

                            await sim.YieldAsync();
                        }
                    });
                }

                await Task.WhenAll(workers);
                return string.Join("|", trace);
            });
    }

    [Fact]
    public void FixedLruCache_UnderAsyncMutex_EvictionAccounting_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                using var mutex = new AsyncMutex<FixedLruCache<int, int>>(new FixedLruCache<int, int>(capacity: 6));
                int inserted = 0;
                int evicted = 0;
                int removed = 0;

                var workers = new Task[4];
                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            await sim.YieldAsync();
                            using AsyncMutexGuard<FixedLruCache<int, int>> guard = await mutex.LockAsync();
                            FixedLruCache<int, int> lru = guard.Value;

                            int key = sim.Random.NextInt(0, 14);
                            if (sim.Random.NextInt(0, 4) == 0)
                            {
                                if (lru.TryRemove(key, out _))
                                {
                                    removed++;
                                }
                            }
                            else if (!lru.ContainsKey(key))
                            {
                                inserted++;
                                if (lru.Set(key, (workerId * 100) + i, out _, out _))
                                {
                                    evicted++;
                                }
                            }
                            else
                            {
                                Assert.True(lru.TryGet(key, out _));
                            }

                            Assert.Equal(inserted - evicted - removed, lru.Count);
                            Assert.InRange(lru.Count, 0, lru.Capacity);
                        }
                    });
                }

                await Task.WhenAll(workers);
            });
    }
}
