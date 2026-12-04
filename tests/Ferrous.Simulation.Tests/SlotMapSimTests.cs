using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Faultline 1.6.1 deterministic simulation tests targeting <see cref="SlotMap{T}"/> generational ABA
/// rejection, cross-map key isolation, growth/clear preservation, and exact model-checked accounting.
/// </summary>
public sealed class SlotMapSimTests
{
    [Fact]
    public void SlotMap_ModelCheckedGenerationalAbaAndCrossMapIsolation_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(25),
            async sim =>
            {
                using var lockA = new AsyncMutex<SlotMap<long>>(new SlotMap<long>(initialCapacity: 4, allowGrowth: true));
                using var lockB = new AsyncMutex<SlotMap<long>>(new SlotMap<long>(initialCapacity: 4, allowGrowth: false));

                var modelA = new Dictionary<SlotKey, long>();
                var staleA = new List<SlotKey>();
                var keysB = new List<SlotKey>();
                var metaGate = new Lock();

                var workers = new Task[4];
                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int step = 0; step < 12; step++)
                        {
                            await sim.YieldAsync();

                            // Exercise map A against reference model
                            using (AsyncMutexGuard<SlotMap<long>> guardA = await lockA.LockAsync())
                            {
                                SlotMap<long> mapA = guardA.Value;
                                int op = sim.Random.NextInt(0, 10);

                                lock (metaGate)
                                {
                                    if (op < 5)
                                    {
                                        long val = (workerId * 1000L) + step;
                                        SlotKey key = mapA.Insert(val);
                                        modelA[key] = val;
                                    }
                                    else if (op < 8 && modelA.Count > 0)
                                    {
                                        SlotKey pick = modelA.Keys.ElementAt(sim.Random.NextInt(0, modelA.Count));
                                        Assert.True(mapA.TryRemove(pick, out long removed));
                                        Assert.Equal(modelA[pick], removed);
                                        modelA.Remove(pick);
                                        if (staleA.Count < 32)
                                        {
                                            staleA.Add(pick);
                                        }
                                    }
                                    else if (op == 8 && modelA.Count > 0)
                                    {
                                        foreach (SlotKey k in modelA.Keys)
                                        {
                                            if (staleA.Count < 32)
                                            {
                                                staleA.Add(k);
                                            }
                                        }

                                        mapA.Clear();
                                        modelA.Clear();
                                    }

                                    // Verify exact count & live values
                                    Assert.Equal(modelA.Count, mapA.Count);
                                    foreach (KeyValuePair<SlotKey, long> kv in modelA)
                                    {
                                        Assert.True(mapA.TryGet(kv.Key, out long actual));
                                        Assert.Equal(kv.Value, actual);
                                    }

                                    // Verify every stale key is rejected
                                    foreach (SlotKey stale in staleA)
                                    {
                                        Assert.False(mapA.ContainsKey(stale));
                                        Assert.False(mapA.TryGet(stale, out _));
                                    }

                                    // Verify every foreign key from map B is rejected
                                    foreach (SlotKey foreign in keysB)
                                    {
                                        Assert.False(mapA.ContainsKey(foreign));
                                        Assert.Throws<InvalidOperationException>(() => _ = mapA.GetRef(foreign));
                                    }
                                }
                            }

                            // Also insert/remove in bounded map B to produce foreign keys
                            using (AsyncMutexGuard<SlotMap<long>> guardB = await lockB.LockAsync())
                            {
                                SlotMap<long> mapB = guardB.Value;
                                if (mapB.TryInsert(step, out SlotKey kb))
                                {
                                    lock (metaGate)
                                    {
                                        if (keysB.Count < 8)
                                        {
                                            keysB.Add(kb);
                                        }
                                    }
                                }
                                else
                                {
                                    mapB.Clear();
                                }
                            }
                        }
                    });
                }

                await Task.WhenAll(workers);
            });
    }
}
