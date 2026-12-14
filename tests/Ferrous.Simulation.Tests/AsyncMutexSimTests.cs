using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class AsyncMutexSimTests
{
    private sealed class Ledger
    {
        public long Left { get; set; }

        public long Right { get; set; }
    }

    [Fact]
    public void AsyncMutex_MultiSeed_ExclusionConservationAndCancellationStorm()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(50),
            async sim =>
            {
                using var mutex = new AsyncMutex<Ledger>(new Ledger { Left = 10_000, Right = 0 });
                int activeHolders = 0;
                int overlapViolations = 0;
                long transfers = 0;
                long tryLockHits = 0;

                const int workerCount = 6;
                const int opsPerWorker = 15;
                Task[] workers = new Task[workerCount];

                for (int w = 0; w < workerCount; w++)
                {
                    int workerId = w;
                    workers[w] = sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < opsPerWorker; i++)
                        {
                            if (sim.Random.NextBool(0.25))
                            {
                                if (mutex.TryLock(out AsyncMutexGuard<Ledger> tryGuard))
                                {
                                    using (tryGuard)
                                    {
                                        if (Interlocked.Increment(ref activeHolders) != 1)
                                        {
                                            Interlocked.Increment(ref overlapViolations);
                                        }

                                        tryGuard.Value.Left--;
                                        tryGuard.Value.Right++;
                                        Assert.Equal(10_000, tryGuard.Value.Left + tryGuard.Value.Right);
                                        Interlocked.Increment(ref transfers);
                                        Interlocked.Increment(ref tryLockHits);
                                        Interlocked.Decrement(ref activeHolders);
                                    }
                                }

                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                                continue;
                            }

                            using var cts = sim.Random.NextBool(0.3)
                                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 8)))
                                : new CancellationTokenSource();

                            try
                            {
                                using AsyncMutexGuard<Ledger> guard = await mutex.LockAsync(cts.Token);
                                if (Interlocked.Increment(ref activeHolders) != 1)
                                {
                                    Interlocked.Increment(ref overlapViolations);
                                }

                                guard.Value.Left--;
                                if (sim.Random.NextBool(0.5))
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)));
                                }
                                else
                                {
                                    await sim.Engine.YieldAsync();
                                }

                                guard.Value.Right++;
                                Assert.Equal(10_000, guard.Value.Left + guard.Value.Right);
                                Interlocked.Increment(ref transfers);
                                Interlocked.Decrement(ref activeHolders);
                            }
                            catch (OperationCanceledException)
                            {
                                // Expected under virtual timeout cancellation.
                            }

                            _ = workerId;
                        }
                    });
                }

                await Task.WhenAll(workers);

                Assert.Equal(0, overlapViolations);
                Assert.Equal(0, activeHolders);
                Assert.True(transfers > 0);
                Assert.True(tryLockHits >= 0);

                using AsyncMutexGuard<Ledger> finalGuard = await mutex.LockAsync();
                Assert.Equal(10_000, finalGuard.Value.Left + finalGuard.Value.Right);
                Assert.Equal(transfers, finalGuard.Value.Right);
            });
    }

    [Fact]
    public void AsyncMutex_DisposeWhileWaitersQueued_FaultsWaitersWithoutDeadlock()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(25),
            async sim =>
            {
                var mutex = new AsyncMutex<int>(1);
                var holderAcquired = new TaskCompletionSource();
                var holderRelease = new TaskCompletionSource();

                Task holder = sim.Engine.StartHostTask(null, async () =>
                {
                    using AsyncMutexGuard<int> guard = await mutex.LockAsync();
                    holderAcquired.TrySetResult();
                    await holderRelease.Task;
                });

                await holderAcquired.Task;

                Task waiter1 = sim.Engine.StartHostTask(null, async () =>
                {
                    await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    {
                        using AsyncMutexGuard<int> guard = await mutex.LockAsync();
                        _ = guard.Value;
                    });
                });

                Task waiter2 = sim.Engine.StartHostTask(null, async () =>
                {
                    await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                    {
                        using AsyncMutexGuard<int> guard = await mutex.LockAsync();
                        _ = guard.Value;
                    });
                });

                // Give waiters time to enqueue behind the active holder.
                await sim.DelayAsync(TimeSpan.FromMilliseconds(5));

                // Disposing the mutex must wake/fault queued waiters instead of hanging forever.
                mutex.Dispose();

                await Task.WhenAll(waiter1, waiter2);

                // Releasing the original holder after Dispose must not throw on guard.Dispose().
                holderRelease.TrySetResult();
                await holder;
            });
    }

    [Fact]
    public void AsyncMutex_DisposeWhileHeld_GuardDisposeDoesNotThrow()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                var mutex = new AsyncMutex<int>(42);
                using AsyncMutexGuard<int> guard = await mutex.LockAsync();
                Assert.Equal(42, guard.Value);

                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                mutex.Dispose();

                // Guard disposal must succeed cleanly even if the owning mutex was already disposed.
                guard.Dispose();
            });
    }

    [Fact]
    public void AsyncMutex_DoubleDisposeCopiedGuard_DoesNotCorruptState()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(1);
                AsyncMutexGuard<int> guard = await mutex.LockAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncMutexGuard<int> copy = guard;
#pragma warning restore FE0205

                guard.Dispose();
                copy.Dispose();

                using AsyncMutexGuard<int> next = await mutex.LockAsync();
                next.Value = 2;
                Assert.Equal(2, next.Value);

                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void AsyncMutex_BitForBitDeterministicReplay_AcrossRepeatedRuns()
    {
        string trace = SimRunner.AssertDeterministic(
            seed: 4242UL,
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                var log = new List<string>();

                Task[] workers = Enumerable.Range(0, 4).Select(id => sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        using AsyncMutexGuard<int> guard = await mutex.LockAsync();
                        guard.Value++;
                        log.Add($"w{id}:{guard.Value}@{sim.Engine.Elapsed.TotalMilliseconds:F0}");
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                    }
                })).ToArray();

                await Task.WhenAll(workers);
                return string.Join("|", log);
            },
            runs: 5);

        Assert.NotEmpty(trace);
    }

    [Fact]
    public void AsyncMutex_ExploreSchedules_PooledWaiterRecyclingAcrossGrantCancelAndDispose()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                int active = 0;

                for (int round = 0; round < 3; round++)
                {
                    AsyncMutexGuard<int> holder = await mutex.LockAsync();
                    using var cts = new CancellationTokenSource();

                    Task w1 = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncMutexGuard<int> g = await mutex.LockAsync(cts.Token);
                            Assert.Equal(1, Interlocked.Increment(ref active));
                            g.Value++;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref active);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task w2 = sim.Engine.StartHostTask(null, async () =>
                    {
                        using AsyncMutexGuard<int> g = await mutex.LockAsync();
                        Assert.Equal(1, Interlocked.Increment(ref active));
                        g.Value++;
                        await sim.Engine.YieldAsync();
                        Interlocked.Decrement(ref active);
                    });

                    Task canceler = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        cts.Cancel();
                    });

                    await sim.Engine.YieldAsync();
                    holder.Dispose();

                    await Task.WhenAll(w1, w2, canceler);
                }

                Assert.Equal(0, active);
                Assert.True(mutex.TryLock(out AsyncMutexGuard<int> finalCheck));
                Assert.True(finalCheck.Value >= 3);
                finalCheck.Dispose();
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = SimConfig.Seeds(40),
            });

        Assert.True(result.SchedulesExplored > 0);
    }

    [Fact]
    public void AsyncMutex_PctDepth4_FourActorPooledWaiterRecyclingAndDisposeAba()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                int active = 0;

                for (int round = 0; round < 3; round++)
                {
                    AsyncMutexGuard<int> holder = await mutex.LockAsync();
                    using var ctsA = new CancellationTokenSource();
                    using var ctsB = new CancellationTokenSource();

                    Task waiterA = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncMutexGuard<int> g = await mutex.LockAsync(ctsA.Token);
                            Assert.Equal(1, Interlocked.Increment(ref active));
                            g.Value++;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref active);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task waiterB = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncMutexGuard<int> g = await mutex.LockAsync(ctsB.Token);
                            Assert.Equal(1, Interlocked.Increment(ref active));
                            g.Value++;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref active);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task canceler = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        ctsA.Cancel();
                        await sim.Engine.YieldAsync();
                        ctsB.Cancel();
                    });

                    Task releaser = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        holder.Dispose();
                    });

                    await Task.WhenAll(waiterA, waiterB, canceler, releaser);
                }

                Assert.Equal(0, active);
                Assert.True(mutex.TryLock(out AsyncMutexGuard<int> probe));
                probe.Dispose();
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Pct,
                PctBugDepth = 4,
                MaxSchedules = SimConfig.Seeds(40),
            });

        Assert.True(result.SchedulesExplored > 0);
    }
}
