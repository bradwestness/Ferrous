using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.1 deterministic simulation tests targeting <see cref="SpscRingBuffer{T}"/>
/// wait-free FIFO ordering, wraparound batch span copies, and cached-peer visibility under blanket preemption.
/// </summary>
public sealed class SpscRingBufferSimTests
{
    [Fact]
    public void SpscRingBuffer_SingleAndBatchWraparoundFifo_Explore()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                (SpscProducer<int> producer, SpscConsumer<int> consumer) = SpscRingBuffer.Create<int>(capacity: 8);
                const int Total = 48;
                int[] readBack = new int[Total];
                int readIdx = 0;

                Task prod = sim.Engine.StartHostTask(null, async () =>
                {
                    int next = 0;
                    int[] batch = new int[5];
                    while (next < Total)
                    {
                        if (sim.Random.NextInt(0, 2) == 0)
                        {
                            if (producer.TryWrite(next))
                            {
                                next++;
                            }
                            else
                            {
                                await sim.YieldAsync();
                            }
                        }
                        else
                        {
                            int count = Math.Min(sim.Random.NextInt(1, batch.Length + 1), Total - next);
                            for (int i = 0; i < count; i++)
                            {
                                batch[i] = next + i;
                            }

                            int written = producer.TryWrite(batch.AsSpan(0, count));
                            next += written;
                            if (written == 0)
                            {
                                await sim.YieldAsync();
                            }
                        }
                    }
                });

                Task cons = sim.Engine.StartHostTask(null, async () =>
                {
                    int[] batch = new int[5];
                    while (readIdx < Total)
                    {
                        if (sim.Random.NextInt(0, 2) == 0)
                        {
                            if (consumer.TryRead(out int item))
                            {
                                readBack[readIdx++] = item;
                            }
                            else
                            {
                                await sim.YieldAsync();
                            }
                        }
                        else
                        {
                            int want = Math.Min(sim.Random.NextInt(1, batch.Length + 1), Total - readIdx);
                            int got = consumer.TryRead(batch.AsSpan(0, want));
                            for (int i = 0; i < got; i++)
                            {
                                readBack[readIdx++] = batch[i];
                            }

                            if (got == 0)
                            {
                                await sim.YieldAsync();
                            }
                        }
                    }
                });

                await sim.AssertProgressAsync(
                    Task.WhenAll(prod, cons),
                    within: TimeSpan.FromSeconds(5),
                    description: "SPSC producer and consumer must transfer all items in exact FIFO order");

                Assert.Equal(Total, readIdx);
                for (int i = 0; i < Total; i++)
                {
                    Assert.Equal(i, readBack[i]);
                }

                Assert.True(consumer.IsEmpty);
            });
    }

    [Fact]
    public void SpscRingBuffer_BoundedPreemptionWraparound_ExploreSchedules()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                (SpscProducer<int> producer, SpscConsumer<int> consumer) = SpscRingBuffer.Create<int>(capacity: 4);
                const int Total = 12;
                int received = 0;

                Task prod = sim.Engine.StartHostTask(null, async () =>
                {
                    int sent = 0;
                    int[] chunk = new int[3];
                    while (sent < Total)
                    {
                        int n = Math.Min(3, Total - sent);
                        for (int i = 0; i < n; i++)
                        {
                            chunk[i] = sent + i;
                        }

                        int wrote = producer.TryWrite(chunk.AsSpan(0, n));
                        sent += wrote;
                        if (wrote == 0)
                        {
                            await sim.DelayAsync(TimeSpan.FromTicks(1));
                        }
                        else
                        {
                            await sim.YieldAsync();
                        }
                    }
                });

                Task cons = sim.Engine.StartHostTask(null, async () =>
                {
                    while (received < Total)
                    {
                        if (consumer.TryPeek(out int peek))
                        {
                            Assert.Equal(received, peek);
                            Assert.True(consumer.TryRead(out int actual));
                            Assert.Equal(received, actual);
                            received++;
                            await sim.YieldAsync();
                        }
                        else
                        {
                            await sim.DelayAsync(TimeSpan.FromTicks(1));
                        }
                    }
                });

                await Task.WhenAll(prod, cons);
                Assert.Equal(Total, received);
                Assert.True(consumer.IsEmpty);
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
    public void SpscRingBuffer_BitForBitDeterministicReplay()
    {
        SimRunner.AssertDeterministic(
            seed: 5511,
            async sim =>
            {
                (SpscProducer<int> producer, SpscConsumer<int> consumer) = SpscRingBuffer.Create<int>(capacity: 4);
                var events = new List<string>();
                var gate = new Lock();
                const int Total = 16;

                Task p = sim.Engine.StartHostTask(null, async () =>
                {
                    int i = 0;
                    while (i < Total)
                    {
                        if (producer.TryWrite(i))
                        {
                            lock (gate)
                            {
                                events.Add($"W{i}");
                            }

                            i++;
                        }

                        await sim.YieldAsync();
                    }
                });

                Task c = sim.Engine.StartHostTask(null, async () =>
                {
                    int got = 0;
                    while (got < Total)
                    {
                        if (consumer.TryRead(out int v))
                        {
                            Assert.Equal(got, v);
                            lock (gate)
                            {
                                events.Add($"R{v}");
                            }

                            got++;
                        }

                        await sim.YieldAsync();
                    }
                });

                await Task.WhenAll(p, c);
                return string.Join(",", events);
            });
    }
}
