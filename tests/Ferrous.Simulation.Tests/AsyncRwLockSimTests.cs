using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class AsyncRwLockSimTests
{
    private sealed class Ledger
    {
        public long Left { get; set; }

        public long Right { get; set; }
    }

    [Fact]
    public void AsyncRwLock_MultiSeed_ExclusionFairnessAndCancellationStorm()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(50),
            async sim =>
            {
                using var rw = new AsyncRwLock<Ledger>(new Ledger { Left = 50_000, Right = 0 });
                int activeReaders = 0;
                int activeWriters = 0;
                int overlapViolations = 0;
                long totalReads = 0;
                long totalWrites = 0;

                const int readerCount = 6;
                const int writerCount = 3;
                const int opsPerWorker = 15;

                var tasks = new List<Task>(readerCount + writerCount);

                for (int r = 0; r < readerCount; r++)
                {
                    tasks.Add(sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < opsPerWorker; i++)
                        {
                            using var cts = sim.Random.NextBool(0.35)
                                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)))
                                : new CancellationTokenSource();

                            try
                            {
                                using AsyncReadGuard<Ledger> guard = await rw.ReadAsync(cts.Token);
                                int curReaders = Interlocked.Increment(ref activeReaders);
                                if (Volatile.Read(ref activeWriters) != 0 || curReaders <= 0)
                                {
                                    Interlocked.Increment(ref overlapViolations);
                                }

                                Assert.Equal(50_000, guard.Value.Left + guard.Value.Right);
                                if (sim.Random.NextBool(0.5))
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                                }
                                else
                                {
                                    await sim.Engine.YieldAsync();
                                }

                                Interlocked.Decrement(ref activeReaders);
                                Interlocked.Increment(ref totalReads);
                            }
                            catch (OperationCanceledException)
                            {
                                // Expected under virtual timeout cancellation.
                            }
                        }
                    }));
                }

                for (int w = 0; w < writerCount; w++)
                {
                    tasks.Add(sim.Engine.StartHostTask(null, async () =>
                    {
                        for (int i = 0; i < opsPerWorker; i++)
                        {
                            using var cts = sim.Random.NextBool(0.35)
                                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)))
                                : new CancellationTokenSource();

                            try
                            {
                                using AsyncWriteGuard<Ledger> guard = await rw.WriteAsync(cts.Token);
                                int curWriters = Interlocked.Increment(ref activeWriters);
                                if (curWriters != 1 || Volatile.Read(ref activeReaders) != 0)
                                {
                                    Interlocked.Increment(ref overlapViolations);
                                }

                                guard.Value.Left--;
                                if (sim.Random.NextBool(0.5))
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                                }
                                else
                                {
                                    await sim.Engine.YieldAsync();
                                }

                                guard.Value.Right++;
                                Assert.Equal(50_000, guard.Value.Left + guard.Value.Right);
                                Interlocked.Decrement(ref activeWriters);
                                Interlocked.Increment(ref totalWrites);
                            }
                            catch (OperationCanceledException)
                            {
                                // Expected under virtual timeout cancellation.
                            }
                        }
                    }));
                }

                await Task.WhenAll(tasks);

                Assert.Equal(0, overlapViolations);
                Assert.Equal(0, activeReaders);
                Assert.Equal(0, activeWriters);
                Assert.True(totalReads > 0);
                Assert.True(totalWrites > 0);

                using AsyncReadGuard<Ledger> finalRead = await rw.ReadAsync();
                Assert.Equal(50_000, finalRead.Value.Left + finalRead.Value.Right);
                Assert.Equal(totalWrites, finalRead.Value.Right);
            });
    }

    [Fact]
    public void AsyncRwLock_DisposeWhileActiveAndQueued_CleanlyFaultsAllWaiters()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(40),
            async sim =>
            {
                var rw = new AsyncRwLock<int>(7);
                var holderAcquired = new TaskCompletionSource();
                var releaseHolder = new TaskCompletionSource();

                Task activeWriter = sim.Engine.StartHostTask(null, async () =>
                {
                    using AsyncWriteGuard<int> guard = await rw.WriteAsync();
                    guard.Value = 99;
                    holderAcquired.TrySetResult();
                    await releaseHolder.Task;
                });

                await holderAcquired.Task;

                var queued = new List<Task>();
                for (int i = 0; i < 6; i++)
                {
                    bool isWriter = (i % 2) == 0;
                    queued.Add(sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 3)));
                        using var cts = sim.Random.NextBool(0.3)
                            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 8)))
                            : new CancellationTokenSource();

                        try
                        {
                            if (isWriter)
                            {
                                using AsyncWriteGuard<int> g = await rw.WriteAsync(cts.Token);
                                _ = g.Value;
                            }
                            else
                            {
                                using AsyncReadGuard<int> g = await rw.ReadAsync(cts.Token);
                                _ = g.Value;
                            }

                            Assert.Fail("Waiter should not acquire lock after owner disposed before release.");
                        }
                        catch (ObjectDisposedException)
                        {
                            // Expected when Dispose runs first.
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected when timeout fires before Dispose.
                        }
                    }));
                }

                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(3, 8)));
                rw.Dispose();

                await Task.WhenAll(queued);

                releaseHolder.TrySetResult();
                await activeWriter;
            });
    }

    [Fact]
    public void AsyncRwLock_CancelledWriterAtHead_UnblocksQueuedReadersAcrossSeeds()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(10);
                using AsyncReadGuard<int> initialReader = await rw.ReadAsync();

                using var writerCts = new CancellationTokenSource();
                Task queuedWriter = sim.Engine.StartHostTask(null, async () =>
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    {
                        using AsyncWriteGuard<int> w = await rw.WriteAsync(writerCts.Token);
                        _ = w.Value;
                    });
                });

                await sim.DelayAsync(TimeSpan.FromMilliseconds(2));

                int unblockedReaders = 0;
                Task[] blockedReaders = Enumerable.Range(0, 4).Select(_ => sim.Engine.StartHostTask(null, async () =>
                {
                    using AsyncReadGuard<int> r = await rw.ReadAsync();
                    Assert.Equal(10, r.Value);
                    Interlocked.Increment(ref unblockedReaders);
                })).ToArray();

                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)));
                writerCts.Cancel();

                // Readers behind the canceled writer must unblock EVEN WHILE initialReader still holds read lock!
                await Task.WhenAll(blockedReaders);
                await queuedWriter;
                Assert.Equal(4, unblockedReaders);

                initialReader.Dispose();
            });
    }

    [Fact]
    public void AsyncRwLock_DoubleDisposeCopiedGuards_DoesNotUnderflowOrDeadlock()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(5);

                AsyncReadGuard<int> r1 = await rw.ReadAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncReadGuard<int> rCopy = r1;
#pragma warning restore FE0205
                r1.Dispose();
                rCopy.Dispose();

                AsyncWriteGuard<int> w1 = await rw.WriteAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncWriteGuard<int> wCopy = w1;
#pragma warning restore FE0205
                w1.Value = 42;
                w1.Dispose();
                wCopy.Dispose();

                using AsyncReadGuard<int> finalRead = await rw.ReadAsync();
                Assert.Equal(42, finalRead.Value);
                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void AsyncRwLock_BitForBitDeterministicReplay_AcrossRepeatedRuns()
    {
        string trace = SimRunner.AssertDeterministic(
            seed: 9001UL,
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(0);
                var log = new List<string>();

                Task[] workers = Enumerable.Range(0, 5).Select(id => sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < 5; i++)
                    {
                        if (id % 2 == 0)
                        {
                            using AsyncWriteGuard<int> w = await rw.WriteAsync();
                            w.Value++;
                            log.Add($"W{id}={w.Value}");
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                        }
                        else
                        {
                            using AsyncReadGuard<int> r = await rw.ReadAsync();
                            log.Add($"R{id}={r.Value}");
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                        }
                    }
                })).ToArray();

                await Task.WhenAll(workers);
                return string.Join("|", log);
            },
            runs: 5);

        Assert.NotEmpty(trace);
    }

    [Fact]
    public void AsyncRwLock_SweepCancellation_NeverLeaksReadOrWritePermit()
    {
        AsyncRwLock<int>? sharedRw = null;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                sharedRw = new AsyncRwLock<int>(0);
                using AsyncWriteGuard<int> holder = await sharedRw.WriteAsync(CancellationToken.None);

                Task releaser = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: CancellationToken.None);
                    holder.Dispose();
                });

                try
                {
                    using (AsyncReadGuard<int> r = await sharedRw.ReadAsync(ct))
                    {
                        _ = r.Value;
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(3), cancellationToken: ct);
                    }

                    using AsyncWriteGuard<int> w = await sharedRw.WriteAsync(ct);
                    w.Value++;
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(3), cancellationToken: ct);
                }
                finally
                {
                    await releaser;
                }
            },
            _ =>
            {
                Assert.NotNull(sharedRw);
                // After sweep teardown, an immediate exclusive write acquisition must succeed synchronously.
                ValueTask<AsyncWriteGuard<int>> probe = sharedRw!.WriteAsync(CancellationToken.None);
                Assert.True(probe.IsCompletedSuccessfully, "AsyncRwLock permit was leaked after cancellation!");
                probe.Result.Dispose();
                sharedRw.Dispose();
            },
            seed: 7);

        Assert.True(result.TestedPoints >= 2);
    }

    [Fact]
    public void AsyncRwLock_ExploreSchedules_PooledWaiterRecyclingAcrossReadWriteAndCancel()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(0);
                int activeReaders = 0;
                int activeWriters = 0;

                for (int round = 0; round < 3; round++)
                {
                    AsyncWriteGuard<int> holder = await rw.WriteAsync();
                    using var cts = new CancellationTokenSource();

                    Task r1 = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncReadGuard<int> g = await rw.ReadAsync(cts.Token);
                            Interlocked.Increment(ref activeReaders);
                            Assert.Equal(0, Volatile.Read(ref activeWriters));
                            _ = g.Value;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref activeReaders);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task w1 = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncWriteGuard<int> g = await rw.WriteAsync(cts.Token);
                            Assert.Equal(1, Interlocked.Increment(ref activeWriters));
                            Assert.Equal(0, Volatile.Read(ref activeReaders));
                            g.Value++;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref activeWriters);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task r2 = sim.Engine.StartHostTask(null, async () =>
                    {
                        using AsyncReadGuard<int> g = await rw.ReadAsync();
                        Interlocked.Increment(ref activeReaders);
                        Assert.Equal(0, Volatile.Read(ref activeWriters));
                        _ = g.Value;
                        await sim.Engine.YieldAsync();
                        Interlocked.Decrement(ref activeReaders);
                    });

                    Task canceler = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        cts.Cancel();
                    });

                    await sim.Engine.YieldAsync();
                    holder.Dispose();

                    await Task.WhenAll(r1, w1, r2, canceler);
                }

                Assert.Equal(0, activeReaders);
                Assert.Equal(0, activeWriters);
                ValueTask<AsyncWriteGuard<int>> finalCheck = rw.WriteAsync();
                Assert.True(finalCheck.IsCompletedSuccessfully);
                finalCheck.Result.Dispose();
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
    public void AsyncRwLock_PctDepth4_FourActorReadWriteCancelRecycleAba()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(0);
                int activeReaders = 0;
                int activeWriters = 0;

                for (int round = 0; round < 3; round++)
                {
                    AsyncWriteGuard<int> holder = await rw.WriteAsync();
                    using var ctsW = new CancellationTokenSource();
                    using var ctsR = new CancellationTokenSource();

                    Task queuedWriter = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncWriteGuard<int> g = await rw.WriteAsync(ctsW.Token);
                            Assert.Equal(1, Interlocked.Increment(ref activeWriters));
                            Assert.Equal(0, Volatile.Read(ref activeReaders));
                            g.Value++;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref activeWriters);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task queuedReaderA = sim.Engine.StartHostTask(null, async () =>
                    {
                        try
                        {
                            using AsyncReadGuard<int> g = await rw.ReadAsync(ctsR.Token);
                            Interlocked.Increment(ref activeReaders);
                            Assert.Equal(0, Volatile.Read(ref activeWriters));
                            _ = g.Value;
                            await sim.Engine.YieldAsync();
                            Interlocked.Decrement(ref activeReaders);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    Task queuedReaderB = sim.Engine.StartHostTask(null, async () =>
                    {
                        using AsyncReadGuard<int> g = await rw.ReadAsync();
                        Interlocked.Increment(ref activeReaders);
                        Assert.Equal(0, Volatile.Read(ref activeWriters));
                        _ = g.Value;
                        await sim.Engine.YieldAsync();
                        Interlocked.Decrement(ref activeReaders);
                    });

                    Task canceler = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        ctsW.Cancel();
                        await sim.Engine.YieldAsync();
                        ctsR.Cancel();
                    });

                    Task releaser = sim.Engine.StartHostTask(null, async () =>
                    {
                        await sim.Engine.YieldAsync();
                        holder.Dispose();
                    });

                    await Task.WhenAll(queuedWriter, queuedReaderA, queuedReaderB, canceler, releaser);
                }

                Assert.Equal(0, activeReaders);
                Assert.Equal(0, activeWriters);
                ValueTask<AsyncWriteGuard<int>> probe = rw.WriteAsync();
                Assert.True(probe.IsCompletedSuccessfully);
                probe.Result.Dispose();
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
