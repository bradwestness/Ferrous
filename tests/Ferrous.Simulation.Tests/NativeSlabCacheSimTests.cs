using System.Diagnostics.CodeAnalysis;
using Faultline;
using Faultline.Testing;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.1 deterministic simulation tests targeting <see cref="NativeSlabCache{TKey}"/>
/// ref-counted off-heap pins, copy-on-write updates under active readers, stale-copy pin double-dispose
/// resistance, deferred native free on concurrent <see cref="NativeSlabCache{TKey}.Dispose"/>, and
/// bit-for-bit deterministic replay.
/// </summary>
public sealed class NativeSlabCacheSimTests
{
    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing NativeSlabCache per-pin bitmask defense against stale copied pins under Faultline.")]
    public void NativeSlabCache_ConcurrentPinsCopyOnWriteStaleCopiesAndDispose_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var cache = new NativeSlabCache<int>(blockSize: 64, blockCount: 4);
                var stalePins = new List<SlabCachePin>();
                var staleGate = new Lock();
                var workers = new Task[6];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        byte[] payload = new byte[32];
                        for (int step = 1; step <= 10; step++)
                        {
                            int key = sim.Random.NextInt(0, 6);
                            int op = sim.Random.NextInt(0, 10);

                            try
                            {
                                if (op < 5)
                                {
                                    if (cache.TryGet(key, out SlabCachePin pin))
                                    {
                                        SlabCachePin copy = pin;
                                        try
                                        {
                                            // Snapshot first byte, yield across concurrent writers/evictions/dispose,
                                            // and verify every byte stayed identical (zero overwrite while pinned!)
                                            byte marker = pin.Span[0];
                                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 3)));
                                            ReadOnlySpan<byte> after = pin.Span;
                                            Assert.Equal(32, after.Length);
                                            for (int i = 0; i < after.Length; i++)
                                            {
                                                Assert.Equal(marker, after[i]);
                                            }
                                        }
                                        finally
                                        {
                                            pin.Dispose();
                                            lock (staleGate)
                                            {
                                                if (stalePins.Count < 16)
                                                {
                                                    stalePins.Add(copy);
                                                }
                                            }
                                        }
                                    }
                                }
                                else if (op < 8)
                                {
                                    byte marker = (byte)(((workerId + 1) * 19) + step);
                                    payload.AsSpan().Fill(marker);
                                    _ = cache.TrySet(key, payload);
                                }
                                else if (op == 8)
                                {
                                    _ = cache.Remove(key);
                                }
                                else
                                {
                                    cache.Clear();
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                return;
                            }

                            // Adversarially dispose a previously returned stale copy
                            SlabCachePin? attack = null;
                            lock (staleGate)
                            {
                                if (stalePins.Count > 0)
                                {
                                    attack = stalePins[sim.Random.NextInt(0, stalePins.Count)];
                                }
                            }

                            if (attack is { } atk)
                            {
                                atk.Dispose();
                            }
                        }
                    });
                }

                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(4, 15)));
                    cache.Dispose();
                });

                await Task.WhenAll([.. workers, disposer]);
                Assert.True(cache.IsDisposed);
                Assert.Equal(0, cache.ActivePins);
            });
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing copy-on-write, stale pin double-dispose, and deferred free under ExploreSchedules.")]
    public void NativeSlabCache_CopyOnWriteAndDisposeWhilePinned_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var cache = new NativeSlabCache<int>(blockSize: 32, blockCount: 2);
                byte[] v1 = new byte[16];
                v1.AsSpan().Fill(0x11);
                byte[] v2 = new byte[16];
                v2.AsSpan().Fill(0x22);
                cache.Set(1, v1);

                Assert.True(cache.TryGet(1, out SlabCachePin reader1));
                SlabCachePin staleCopy = reader1;
                Assert.True(cache.TryGet(1, out SlabCachePin reader2));

                // Reader1 unpins early; staleCopy tries double-unpinning while reader2 is still active!
                reader1.Dispose();

                Task staleDisposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    staleCopy.Dispose();
                });

                Task updater = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    try
                    {
                        _ = cache.TrySet(1, v2);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected if disposer won first
                    }
                });

                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    cache.Dispose();
                });

                await sim.YieldAsync();

                // Reader2 MUST still observe untouched v1 bytes (0x11) despite updater + staleDisposer + disposer!
                Assert.True(reader2.IsValid);
                ReadOnlySpan<byte> bytes = reader2.Span;
                Assert.Equal(16, bytes.Length);
                for (int i = 0; i < bytes.Length; i++)
                {
                    Assert.Equal((byte)0x11, bytes[i]);
                }

                reader2.Dispose();
                await Task.WhenAll(staleDisposer, updater, disposer);

                Assert.True(cache.IsDisposed);
                Assert.Equal(0, cache.ActivePins);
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
    public void NativeSlabCache_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 6161,
            async sim =>
            {
                using var cache = new NativeSlabCache<int>(blockSize: 32, blockCount: 3);
                var log = new List<string>();
                var gate = new Lock();
                var workers = new Task[4];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        byte[] data = new byte[8];
                        for (int i = 0; i < 5; i++)
                        {
                            int k = sim.Random.NextInt(0, 5);
                            if (i % 2 == 0)
                            {
                                data.AsSpan().Fill((byte)((workerId * 10) + i + 1));
                                bool ok = cache.TrySet(k, data, out bool ev, out int ek);
                                lock (gate)
                                {
                                    log.Add(ok ? (ev ? $"S{k}:E{ek}" : $"S{k}") : $"F{k}");
                                }
                            }
                            else if (cache.TryGet(k, out SlabCachePin pin))
                            {
                                using (pin)
                                {
                                    byte b = pin.Span[0];
                                    lock (gate)
                                    {
                                        log.Add($"G{k}={b}");
                                    }

                                    await sim.YieldAsync();
                                    Assert.Equal(b, pin.Span[0]);
                                }
                            }
                            else
                            {
                                lock (gate)
                                {
                                    log.Add($"M{k}");
                                }
                            }

                            await sim.YieldAsync();
                        }
                    });
                }

                await Task.WhenAll(workers);
                return string.Join("|", log);
            });
    }
}
