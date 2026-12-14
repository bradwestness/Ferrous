using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.1 deterministic simulation tests targeting <see cref="WatchChannel"/>
/// multi-reader coalescing, cancel-vs-send races, close notifications, per-await cancellation sweeps,
/// bounded-preemption schedule exploration, and bit-for-bit deterministic replay.
/// </summary>
public sealed class WatchChannelSimTests
{
    [Fact]
    public void WatchChannel_MultiReaderCoalescingAndClose_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                var pool = new ValueTaskSourcePool<bool>(maxCapacity: 16);
                (WatchSender<int> tx, WatchReceiver<int> rx0) = WatchChannel.Create(0, pool);
                WatchReceiver<int>[] receivers = [rx0, rx0.Clone(), tx.Subscribe(), tx.Subscribe()];
                int[] lastObserved = new int[receivers.Length];

                const int FinalValue = 20;
                Task writer = sim.Engine.StartHostTask(null, async () =>
                {
                    using (tx)
                    {
                        for (int v = 1; v <= FinalValue; v++)
                        {
                            if (sim.Random.NextInt(0, 2) == 0)
                            {
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 3)));
                            }

                            tx.Send(v);
                        }
                    }
                });

                Task[] readers = new Task[receivers.Length];
                for (int i = 0; i < receivers.Length; i++)
                {
                    int idx = i;
                    WatchReceiver<int> rx = receivers[idx];
                    readers[idx] = sim.Engine.StartHostTask(null, async () =>
                    {
                        int prev = rx.Borrow();
                        while (await rx.WaitForChangeAsync())
                        {
                            int cur = rx.Borrow();
                            Assert.True(cur >= prev, $"WatchChannel value regressed from {prev} to {cur}!");
                            prev = cur;
                            if (sim.Random.NextInt(0, 3) == 0)
                            {
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                            }
                        }

                        lastObserved[idx] = rx.Borrow();
                    });
                }

                await sim.AssertProgressAsync(
                    Task.WhenAll([writer, .. readers]),
                    within: TimeSpan.FromSeconds(5),
                    description: "All WatchChannel receivers must observe final value and exit cleanly on close");

                // Every receiver must see FinalValue when sender closes
                for (int i = 0; i < receivers.Length; i++)
                {
                    Assert.Equal(FinalValue, lastObserved[i]);
                }
            });
    }

    [Fact]
    public void WatchChannel_RacingSendCancelAndClose_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var pool = new ValueTaskSourcePool<bool>(maxCapacity: 4);
                (WatchSender<int> tx, WatchReceiver<int> rx1) = WatchChannel.Create(0, pool);
                WatchReceiver<int> rx2 = rx1.Clone();
                using var cts = new CancellationTokenSource();

                Task sender = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    tx.Send(1);
                    await sim.YieldAsync();
                    tx.Dispose();
                });

                Task canceller = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.YieldAsync();
                    await cts.CancelAsync();
                });

                Task reader1 = sim.Engine.StartHostTask(null, async () =>
                {
                    try
                    {
                        bool changed = await rx1.WaitForChangeAsync(cts.Token);
                        if (changed)
                        {
                            Assert.Equal(1, rx1.Borrow());
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Valid when canceller wins before Send(1)
                    }
                });

                Task reader2 = sim.Engine.StartHostTask(null, async () =>
                {
                    bool sawOne = false;
                    while (await rx2.WaitForChangeAsync())
                    {
                        if (rx2.Borrow() == 1)
                        {
                            sawOne = true;
                        }
                    }

                    Assert.True(sawOne || rx2.Borrow() == 1);
                });

                await Task.WhenAll(sender, canceller, reader1, reader2);
                Assert.True(tx.IsClosed);
                Assert.Equal(1, rx2.Borrow());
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
    public void WatchChannel_SweepCancellation_NeverLeaksWaitersOrHangs()
    {
        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                var pool = new ValueTaskSourcePool<bool>(maxCapacity: 8);
                (WatchSender<int> tx, WatchReceiver<int> rx) = WatchChannel.Create(0, pool);

                Task producer = sim.Engine.StartHostTask(null, async () =>
                {
                    using (tx)
                    {
                        for (int i = 1; i <= 3; i++)
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(3));
                            tx.Send(i);
                        }
                    }
                });

                try
                {
                    while (await rx.WaitForChangeAsync(ct))
                    {
                        _ = rx.Borrow();
                    }
                }
                finally
                {
                    await producer;
                }
            },
            (_, _) => { },
            new SimFaultSweepOptions
            {
                Seed = 13,
                AllowScenarioCancellation = true,
            });

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void WatchChannel_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 8822,
            async sim =>
            {
                var pool = new ValueTaskSourcePool<bool>(maxCapacity: 8);
                (WatchSender<int> tx, WatchReceiver<int> rx1) = WatchChannel.Create(0, pool);
                WatchReceiver<int> rx2 = rx1.Clone();
                var log = new List<string>();
                var gate = new Lock();

                Task p = sim.Engine.StartHostTask(null, async () =>
                {
                    using (tx)
                    {
                        for (int i = 1; i <= 6; i++)
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                            tx.Send(i);
                        }
                    }
                });

                async Task Consume(string name, WatchReceiver<int> rx)
                {
                    while (await rx.WaitForChangeAsync())
                    {
                        int v = rx.Borrow();
                        lock (gate)
                        {
                            log.Add($"{name}:{v}");
                        }

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 3)));
                    }
                }

                await Task.WhenAll(p, Consume("A", rx1), Consume("B", rx2));
                return string.Join(",", log);
            });
    }
}
