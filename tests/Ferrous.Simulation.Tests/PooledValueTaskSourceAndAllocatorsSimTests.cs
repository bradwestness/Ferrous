using System.Diagnostics.CodeAnalysis;
using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.1 deterministic simulation tests targeting <see cref="PooledValueTaskSource"/>,
/// <see cref="PooledValueTaskSource{T}"/>, <see cref="NativeSlabPool"/>, and <see cref="NativeArena"/>
/// under blanket preemption-point injection, bounded-preemption schedule exploration, cancellation/exception
/// sweeps, and bit-for-bit deterministic replay.
/// </summary>
public sealed class PooledValueTaskSourceAndAllocatorsSimTests
{
    [Fact]
    public void Rewriter_FerrousGuardIsRewrittenWithPreemptionPoints()
    {
        SimWorld.AssertAssemblyRewritten(typeof(NativeSlabPool).Assembly);
    }

    [Fact]
    public void PooledValueTaskSource_ConcurrentStormWithStaleAbaAttacks_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
                int completedCount = 0;
                int expectedTotal = 0;
                var stalePairs = new List<(PooledValueTaskSource<int> Source, short StaleToken)>();
                var staleGate = new Lock();

                const int WorkerCount = 6;
                const int RoundsPerWorker = 6;
                var workers = new Task[WorkerCount];

                for (int w = 0; w < WorkerCount; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int r = 0; r < RoundsPerWorker; r++)
                        {
                            bool runAsync = sim.Random.NextInt(0, 2) == 0;
                            PooledValueTaskSource<int> source = pool.Rent(runAsync);
                            short token = source.Token;
                            ValueTask<int> vt = source.AsValueTask(token);
                            int expected = (workerId * 1000) + r;
                            int outcome = sim.Random.NextInt(0, 5); // 0..2 result, 3 fault, 4 cancel

                            // Spawn racing producer + optional stale-token attacker
                            Task producer = sim.Engine.StartHostTask(null, async () =>
                            {
                                if (sim.Random.NextInt(0, 2) == 0)
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 4)));
                                }

                                bool won = outcome switch
                                {
                                    3 => source.TrySetException(token, new InvalidOperationException($"fault-{expected}")),
                                    4 => source.TrySetCanceled(token),
                                    _ => source.TrySetResult(token, expected),
                                };

                                Assert.True(won, $"Legitimate producer for worker {workerId} round {r} unexpectedly lost completion.");

                                // Second completion with same token must always fail
                                Assert.False(source.TrySetResult(token, -999));

                                // Record stale token for later ABA attack on re-rented instances
                                lock (staleGate)
                                {
                                    if (stalePairs.Count < 32)
                                    {
                                        stalePairs.Add((source, token));
                                    }
                                }
                            });

                            // Periodically fire stale ABA completion attempts against previously recycled sources
                            (PooledValueTaskSource<int> Source, short StaleToken)? attack = null;
                            lock (staleGate)
                            {
                                if (stalePairs.Count > 0)
                                {
                                    attack = stalePairs[sim.Random.NextInt(0, stalePairs.Count)];
                                }
                            }

                            if (attack is { } atk)
                            {
                                Assert.False(
                                    atk.Source.TrySetResult(atk.StaleToken, -777),
                                    "Stale producer token unexpectedly completed an active or re-rented PooledValueTaskSource!");
                            }

                            if (outcome == 3)
                            {
                                InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await vt);
                                Assert.Equal($"fault-{expected}", ex.Message);
                            }
                            else if (outcome == 4)
                            {
                                await Assert.ThrowsAsync<OperationCanceledException>(async () => _ = await vt);
                            }
                            else
                            {
                                int actual = await vt;
                                Assert.Equal(expected, actual);
                            }

                            await producer;
                            Interlocked.Increment(ref completedCount);
                        }
                    });
                }

                expectedTotal = WorkerCount * RoundsPerWorker;
                await sim.AssertProgressAsync(
                    Task.WhenAll(workers),
                    within: TimeSpan.FromSeconds(10),
                    description: "all pooled ValueTask workers must complete without lost wakeups");

                Assert.Equal(expectedTotal, Volatile.Read(ref completedCount));
                Assert.True(pool.PooledCount <= pool.MaxCapacity);
                Assert.True(pool.PooledCount >= 1);
            });
    }

    [Fact]
    public void PooledValueTaskSource_RacingCompleteConsumeAndReRent_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var pool = new ValueTaskSourcePool<int>(maxCapacity: 1);

                // Phase 1: race producer completion, rogue second producer, and consumer consumption
                PooledValueTaskSource<int> s1 = pool.Rent(runContinuationsAsynchronously: true);
                short t1 = s1.Token;
                ValueTask<int> vt1 = s1.AsValueTask(t1);

                int p1Won = 0;
                int p2Won = 0;

                Task producer1 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    if (s1.TrySetResult(t1, 100))
                    {
                        Interlocked.Exchange(ref p1Won, 1);
                    }
                });

                Task producer2 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    if (s1.TrySetResult(t1, 200))
                    {
                        Interlocked.Exchange(ref p2Won, 1);
                    }
                });

                int firstResult = await vt1;
                await Task.WhenAll(producer1, producer2);

                Assert.Equal(1, p1Won + p2Won);
                Assert.Equal(p1Won == 1 ? 100 : 200, firstResult);
                Assert.Equal(1, pool.PooledCount);

                // Phase 2: immediately re-rent the exact same object from 1-slot pool while stale t1 attacks concurrently
                PooledValueTaskSource<int> s2 = pool.Rent(runContinuationsAsynchronously: false);
                Assert.Same(s1, s2);
                short t2 = s2.Token;
                ValueTask<int> vt2 = s2.AsValueTask(t2);

                Task staleAttacker = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    Assert.False(s2.TrySetResult(t1, -1));
                    Assert.False(s2.TrySetException(t1, new InvalidOperationException("stale")));
                });

                Task legitProducer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    Assert.True(s2.TrySetResult(t2, 300));
                });

                int secondResult = await vt2;
                await Task.WhenAll(staleAttacker, legitProducer);
                Assert.Equal(300, secondResult);
                Assert.Equal(1, pool.PooledCount);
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
    public void PooledValueTaskSource_NonGeneric_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var pool = new ValueTaskSourcePool(maxCapacity: 1);
                PooledValueTaskSource s1 = pool.Rent(runContinuationsAsynchronously: true);
                short t1 = s1.Token;
                ValueTask vt1 = s1.AsValueTask(t1);

                int winners = 0;
                Task p1 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    if (s1.TrySetResult(t1))
                    {
                        Interlocked.Increment(ref winners);
                    }
                });

                Task p2 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    if (s1.TrySetResult(t1))
                    {
                        Interlocked.Increment(ref winners);
                    }
                });

                await vt1;
                await Task.WhenAll(p1, p2);
                Assert.Equal(1, winners);
                Assert.Equal(1, pool.PooledCount);

                // Re-rent + stale token attack
                PooledValueTaskSource s2 = pool.Rent(runContinuationsAsynchronously: false);
                short t2 = s2.Token;
                ValueTask vt2 = s2.AsValueTask(t2);
                Task p3 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    Assert.False(s2.TrySetResult(t1));
                    Assert.True(s2.TrySetResult(t2));
                });

                await vt2;
                await p3;
                Assert.Equal(1, pool.PooledCount);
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
    public void PooledValueTaskSource_SweepCancellation_NeverLeaksOrHangs()
    {
        ValueTaskSourcePool<int>? lastPool = null;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
                lastPool = pool;

                for (int i = 0; i < 3; i++)
                {
                    PooledValueTaskSource<int> source = pool.Rent();
                    short token = source.Token;
                    ValueTask<int> vt = source.AsValueTask(token);

                    using CancellationTokenRegistration reg = ct.Register(
                        static state =>
                        {
                            var (src, tok, cancelToken) = ((PooledValueTaskSource<int>, short, CancellationToken))state!;
                            _ = src.TrySetCanceled(tok, cancelToken);
                        },
                        (source, token, ct));

                    int value = i + 1;
                    Task producer = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(5));
                        _ = source.TrySetResult(token, value);
                    });

                    try
                    {
                        int actual = await vt;
                        Assert.Equal(value, actual);
                    }
                    finally
                    {
                        await producer;
                    }
                }
            },
            (_, _) =>
            {
                Assert.NotNull(lastPool);
                Assert.True(lastPool.PooledCount >= 1, "Source must be recycled even when canceled at any await point.");
            },
            new SimFaultSweepOptions
            {
                Seed = 3,
                AllowScenarioCancellation = true,
            });

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void PooledValueTaskSource_SweepException_RecyclesSourcesCleanly()
    {
        ValueTaskSourcePool<int>? lastPool = null;

        SimFaultSweepResult result = SimRunner.SweepException(
            async sim =>
            {
                var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
                lastPool = pool;

                for (int i = 0; i < 3; i++)
                {
                    PooledValueTaskSource<int> source = pool.Rent();
                    short token = source.Token;
                    ValueTask<int> vt = source.AsValueTask(token);
                    int expected = i + 10;

                    Task producer = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(3));
                            _ = source.TrySetResult(token, expected);
                        }
                        catch (Exception ex)
                        {
                            _ = source.TrySetException(token, ex);
                        }
                    });

                    try
                    {
                        int actual = await vt;
                        Assert.Equal(expected, actual);
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "injected-sweep-fault")
                    {
                        // Expected fault propagation.
                    }

                    await producer;
                }
            },
            () => new InvalidOperationException("injected-sweep-fault"),
            _ =>
            {
                Assert.NotNull(lastPool);
                Assert.True(lastPool.PooledCount >= 1, "Source must recycle cleanly even when faulted at any await point.");
            },
            seed: 5);

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void PooledValueTaskSource_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 4242,
            async sim =>
            {
                var pool = new ValueTaskSourcePool<int>(maxCapacity: 2);
                var log = new List<int>();
                var logGate = new Lock();
                var tasks = new Task[4];

                for (int w = 0; w < tasks.Length; w++)
                {
                    int workerId = w;
                    tasks[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            PooledValueTaskSource<int> src = pool.Rent();
                            short tok = src.Token;
                            ValueTask<int> vt = src.AsValueTask(tok);
                            int payload = (workerId * 10) + i;

                            Task p = sim.Engine.StartHostTask(null, async () =>
                            {
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                                src.SetResult(tok, payload);
                            });

                            int v = await vt;
                            await p;
                            lock (logGate)
                            {
                                log.Add(v);
                            }
                        }
                    });
                }

                await Task.WhenAll(tasks);
                return string.Join(",", log);
            });
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing NativeSlabPool generation protection against stale copied leases under Faultline.")]
    public void NativeSlabPool_ConcurrentContentionStaleCopiesAndDispose_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var pool = new NativeSlabPool(blockSize: 64, blockCount: 3, alignment: 64);
                var staleCopies = new List<SlabLease>();
                var staleGate = new Lock();

                const int WorkerCount = 6;
                var workers = new Task[WorkerCount];

                for (int w = 0; w < WorkerCount; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int r = 0; r < 6; r++)
                        {
                            SlabLease lease = default;
                            bool rented = false;
                            while (!rented)
                            {
                                try
                                {
                                    rented = pool.TryRent(out lease, clearBlock: true);
                                }
                                catch (ObjectDisposedException)
                                {
                                    return;
                                }

                                if (!rented)
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                                }
                            }

                            SlabLease copy = lease;
                            try
                            {
                                byte marker = (byte)(((workerId + 1) * 17) + r);
                                lease.Span.Fill(marker);

                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));

                                // Verify zero cross-worker corruption while holding the lease
                                ReadOnlySpan<byte> verify = lease.ReadOnlySpan;
                                for (int i = 0; i < verify.Length; i++)
                                {
                                    Assert.Equal(marker, verify[i]);
                                }
                            }
                            finally
                            {
                                lease.Dispose();
                                lock (staleGate)
                                {
                                    if (staleCopies.Count < 16)
                                    {
                                        staleCopies.Add(copy);
                                    }
                                }
                            }

                            // Adversarially dispose a stale copy from an earlier round
                            SlabLease? staleAttack = null;
                            lock (staleGate)
                            {
                                if (staleCopies.Count > 0)
                                {
                                    int idx = sim.Random.NextInt(0, staleCopies.Count);
                                    staleAttack = staleCopies[idx];
                                }
                            }

                            if (staleAttack is { } atk)
                            {
                                atk.Dispose();
                            }
                        }
                    });
                }

                // Race pool.Dispose() once workers are part-way through
                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(5, 18)));
                    pool.Dispose();
                });

                await Task.WhenAll([.. workers, disposer]);
                Assert.True(pool.IsDisposed);
                Assert.Equal(0, pool.ActiveLeases);
                Assert.Equal(0, pool.AvailableBlocks);
            });
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally testing stale copied SlabLease and deferred native free under bounded-preemption schedules.")]
    public void NativeSlabPool_DisposeWhileRentedAndStaleCopy_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var pool = new NativeSlabPool(blockSize: 64, blockCount: 1);

                // Prime a stale copy on slot 0 generation 1
                SlabLease first = pool.Rent();
                SlabLease staleCopy = first;
                first.Dispose();

                // Holder A rents slot 0 generation 2
                SlabLease holderA = pool.Rent(clearBlock: true);
                holderA.Span.Fill(0x5A);
                int holderAReleased = 0;

                Task staleDisposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    staleCopy.Dispose();
                });

                Task poolDisposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    pool.Dispose();
                });

                Task lateRenter = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    try
                    {
                        if (pool.TryRent(out SlabLease rented))
                        {
                            try
                            {
                                Assert.Equal(1, Volatile.Read(ref holderAReleased));
                            }
                            finally
                            {
                                rented.Dispose();
                            }
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Expected once poolDisposer wins
                    }
                });

                await sim.YieldAsync();

                // Holder A's off-heap memory MUST remain live and uncorrupted even if poolDisposer & staleDisposer ran!
                Assert.True(holderA.IsValid);
                ReadOnlySpan<byte> bytes = holderA.ReadOnlySpan;
                for (int i = 0; i < bytes.Length; i++)
                {
                    Assert.Equal((byte)0x5A, bytes[i]);
                }

                Volatile.Write(ref holderAReleased, 1);
                holderA.Dispose();
                await Task.WhenAll(staleDisposer, poolDisposer, lateRenter);

                Assert.True(pool.IsDisposed);
                Assert.Equal(0, pool.ActiveLeases);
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
    public void NativeArena_UnderAsyncMutex_ConcurrentGenerationalFuzz_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(25),
            async sim =>
            {
                using var arena = new NativeArena(capacity: 4096, alignment: 64);
                using var mutex = new AsyncMutex<NativeArena>(arena);
                var recorded = new List<(ArenaRef<long> Ref, ArenaSlice Slice, ArenaSpan<long> Span, ArenaSpan<long> SubSlice, ArenaRef<long> ElemRef, long Expected, ulong Gen)>();
                var recordGate = new Lock();

                var workers = new Task[5];
                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int r = 0; r < 8; r++)
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 3)));

                            using AsyncMutexGuard<NativeArena> guard = await mutex.LockAsync();
                            NativeArena a = guard.Value;

                            if (sim.Random.NextInt(0, 6) == 0 || a.BytesRemaining < 256)
                            {
                                a.Reset(clearMemory: true);
                            }

                            long expected = (workerId * 10_000L) + r;
                            ArenaRef<long> refHandle = a.Allocate(expected);
                            ArenaSlice sliceHandle = a.AllocateBytes(16, alignment: 8);
                            a.GetSpan(sliceHandle).Fill((byte)(workerId + r + 1));
                            ArenaSpan<long> spanHandle = a.AllocateSpan<long>(4, zeroMemory: true);
                            Span<long> typed = a.GetSpan(spanHandle);
                            for (int idx = 0; idx < typed.Length; idx++)
                            {
                                typed[idx] = expected + idx;
                            }

                            ArenaSpan<long> subSlice = spanHandle.Slice(1, 2);
                            ArenaRef<long> elemRef = spanHandle.ElementAt(3);
                            ulong gen = a.Generation;

                            lock (recordGate)
                            {
                                recorded.Add((refHandle, sliceHandle, spanHandle, subSlice, elemRef, expected, gen));

                                // Validate a random previously recorded handle against current generation
                                int pick = sim.Random.NextInt(0, recorded.Count);
                                var sample = recorded[pick];
                                if (sample.Gen == a.Generation)
                                {
                                    Assert.True(a.IsValid(sample.Ref));
                                    Assert.True(a.IsValid(sample.Slice));
                                    Assert.True(a.IsValid(sample.Span));
                                    Assert.True(a.IsValid(sample.SubSlice));
                                    Assert.True(a.IsValid(sample.ElemRef));
                                    Assert.Equal(sample.Expected, a.GetReadOnlyRef(sample.Ref));
                                    Assert.Equal(sample.Expected + 1, a.GetReadOnlySpan(sample.SubSlice)[0]);
                                    Assert.Equal(sample.Expected + 3, a.GetReadOnlyRef(sample.ElemRef));
                                }
                                else
                                {
                                    Assert.False(a.IsValid(sample.Ref));
                                    Assert.False(a.IsValid(sample.Slice));
                                    Assert.False(a.IsValid(sample.Span));
                                    Assert.False(a.IsValid(sample.SubSlice));
                                    Assert.False(a.IsValid(sample.ElemRef));
                                    Assert.Throws<InvalidOperationException>(() => _ = a.GetRef(sample.Ref));
                                    Assert.Throws<InvalidOperationException>(() => _ = a.GetSpan(sample.Slice));
                                    Assert.Throws<InvalidOperationException>(() => _ = a.GetSpan(sample.Span));
                                    Assert.Throws<InvalidOperationException>(() => _ = a.GetSpan(sample.SubSlice));
                                    Assert.Throws<InvalidOperationException>(() => _ = a.GetRef(sample.ElemRef));
                                }
                            }
                        }
                    });
                }

                await Task.WhenAll(workers);
            });
    }

    [Fact]
    public void NativeArena_MultiArenaCrossHandleIsolation_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                using var arenaA = new NativeArena(capacity: 512);
                using var arenaB = new NativeArena(capacity: 512);
                using var lockA = new AsyncMutex<NativeArena>(arenaA);
                using var lockB = new AsyncMutex<NativeArena>(arenaB);

                ArenaRef<long> lastRefA = default;
                ArenaSpan<long> lastSpanA = default;
                ArenaSlice lastSliceB = default;
                var sharedGate = new Lock();

                Task workerA = sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        await sim.YieldAsync();
                        using AsyncMutexGuard<NativeArena> g = await lockA.LockAsync();
                        ArenaRef<long> r = g.Value.Allocate(1000L + i);
                        ArenaSpan<long> sp = g.Value.AllocateSpan<long>(2, zeroMemory: true);
                        g.Value.GetSpan(sp)[1] = 2000L + i;
                        ArenaSlice foreignSlice;
                        lock (sharedGate)
                        {
                            lastRefA = r;
                            lastSpanA = sp.Slice(1, 1);
                            foreignSlice = lastSliceB;
                        }

                        if (!foreignSlice.IsNull)
                        {
                            Assert.False(g.Value.IsValid(foreignSlice));
                            Assert.Throws<InvalidOperationException>(() => _ = g.Value.GetSpan(foreignSlice));
                        }
                    }
                });

                Task workerB = sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        await sim.YieldAsync();
                        using AsyncMutexGuard<NativeArena> g = await lockB.LockAsync();
                        ArenaSlice s = g.Value.AllocateBytes(16, alignment: 8, zeroMemory: true);
                        g.Value.GetSpan(s).Fill((byte)(i + 1));
                        ArenaRef<long> foreignRef;
                        ArenaSpan<long> foreignSpan;
                        lock (sharedGate)
                        {
                            lastSliceB = s;
                            foreignRef = lastRefA;
                            foreignSpan = lastSpanA;
                        }

                        if (!foreignRef.IsNull)
                        {
                            Assert.False(g.Value.IsValid(foreignRef));
                            Assert.Throws<InvalidOperationException>(() => _ = g.Value.GetRef(foreignRef));
                        }

                        if (!foreignSpan.IsNull)
                        {
                            Assert.False(g.Value.IsValid(foreignSpan));
                            Assert.Throws<InvalidOperationException>(() => _ = g.Value.GetSpan(foreignSpan));
                        }
                    }
                });

                await Task.WhenAll(workerA, workerB);
            });
    }

    [Fact]
    public void NativeArena_ArenaSpan_ResetAndDisposeRace_HybridPct()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var arena = new NativeArena(capacity: 512, alignment: 64);
                using var mutex = new AsyncMutex<NativeArena>(arena);
                ArenaSpan<int> published = default;
                ulong publishedGen = 0;
                var publishGate = new Lock();

                Task producer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    using AsyncMutexGuard<NativeArena> g = await mutex.LockAsync();
                    if (g.Value.IsDisposed)
                    {
                        return;
                    }

                    ArenaSpan<int> span = g.Value.AllocateSpan<int>([10, 20, 30, 40]);
                    ArenaSpan<int> sub = span.Slice(1, 2);
                    lock (publishGate)
                    {
                        published = sub;
                        publishedGen = g.Value.Generation;
                    }
                });

                Task reader = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    ArenaSpan<int> local;
                    ulong gen;
                    lock (publishGate)
                    {
                        local = published;
                        gen = publishedGen;
                    }

                    if (local.IsNull)
                    {
                        return;
                    }

                    using AsyncMutexGuard<NativeArena> g = await mutex.LockAsync();
                    if (g.Value.IsDisposed)
                    {
                        Assert.False(g.Value.IsValid(local));
                        Assert.Throws<ObjectDisposedException>(() => _ = g.Value.GetReadOnlySpan(local));
                    }
                    else if (g.Value.Generation == gen)
                    {
                        Assert.True(g.Value.IsValid(local));
                        ReadOnlySpan<int> values = g.Value.GetReadOnlySpan(local);
                        Assert.Equal(20, values[0]);
                        Assert.Equal(30, values[1]);
                    }
                    else
                    {
                        Assert.False(g.Value.IsValid(local));
                        Assert.Throws<InvalidOperationException>(() => _ = g.Value.GetReadOnlySpan(local));
                    }
                });

                Task resetter = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    using AsyncMutexGuard<NativeArena> g = await mutex.LockAsync();
                    if (!g.Value.IsDisposed)
                    {
                        g.Value.Reset(clearMemory: true);
                    }
                });

                Task disposer = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    using AsyncMutexGuard<NativeArena> g = await mutex.LockAsync();
                    g.Value.Dispose();
                });

                await Task.WhenAll(producer, reader, resetter, disposer);
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = SimConfig.Seeds(48),
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void NativeSlabPool_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 9001,
            async sim =>
            {
                using var pool = new NativeSlabPool(blockSize: 32, blockCount: 2);
                var trace = new List<string>();
                var traceGate = new Lock();
                var workers = new Task[4];

                for (int w = 0; w < workers.Length; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            SlabLease lease = default;
                            while (!pool.TryRent(out lease))
                            {
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                            }

                            try
                            {
                                lease.Span[0] = (byte)workerId;
                                lock (traceGate)
                                {
                                    trace.Add($"w{workerId}:r{i}:avail={pool.AvailableBlocks}");
                                }

                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                                Assert.Equal((byte)workerId, lease.ReadOnlySpan[0]);
                            }
                            finally
                            {
                                lease.Dispose();
                            }
                        }
                    });
                }

                await Task.WhenAll(workers);
                return string.Join("|", trace);
            });
    }
}
