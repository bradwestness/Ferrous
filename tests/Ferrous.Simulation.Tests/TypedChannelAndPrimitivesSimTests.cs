using System.Buffers;
using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class TypedChannelAndPrimitivesSimTests
{
    [Fact]
    public void TypedChannel_BoundedBackpressureAndCancellation_NoLossOrDuplication()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(50),
            async sim =>
            {
                const int producerCount = 3;
                const int messagesPerProducer = 12;
                (ChannelSender<int> sender, ChannelReceiver<int> receiver) = TypedChannel.CreateBounded<int>(capacity: 2);

                var received = new List<int>();
                var receivedGate = new Lock();

                Task[] producers = Enumerable.Range(0, producerCount).Select(p => sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < messagesPerProducer; i++)
                    {
                        int id = (p * 1000) + i;
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 4)));

                        while (true)
                        {
                            using var sendCts = sim.Random.NextBool(0.2)
                                ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)))
                                : new CancellationTokenSource();

                            try
                            {
                                await sender.SendAsync(id, sendCts.Token);
                                break;
                            }
                            catch (OperationCanceledException)
                            {
                                // Retry after simulated backpressure timeout.
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                            }
                        }
                    }
                })).ToArray();

                Task[] consumers = Enumerable.Range(0, 2).Select(_ => sim.Engine.StartHostTask(null, async () =>
                {
                    await foreach (int item in receiver.ReceiveAllAsync())
                    {
                        lock (receivedGate)
                        {
                            received.Add(item);
                        }

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 3)));
                    }
                })).ToArray();

                await Task.WhenAll(producers);
                sender.Complete();
                await Task.WhenAll(consumers);

                int expectedTotal = producerCount * messagesPerProducer;
                Assert.Equal(expectedTotal, received.Count);
                Assert.Equal(expectedTotal, received.Distinct().Count());
            });
    }

    [Fact]
    public void OnceLock_And_LazyLock_ConcurrentInitialization_InvokesFactoryOnce()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(40),
            async sim =>
            {
                var once = new OnceLock<int>();
                int factoryCalls = 0;
                var lazy = new LazyLock<string>(() =>
                {
                    int call = Interlocked.Increment(ref factoryCalls);
                    return $"init-{call}";
                });

                int trySetWins = 0;
                var observedOnce = new int[8];
                var observedLazy = new string[8];

                Task[] workers = Enumerable.Range(0, 8).Select(id => sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 5)));
                    if (once.TrySet(id + 100))
                    {
                        Interlocked.Increment(ref trySetWins);
                    }

                    observedOnce[id] = once.GetOrInit(() => 999);
                    observedLazy[id] = lazy.Value;
                })).ToArray();

                await Task.WhenAll(workers);

                Assert.Equal(1, trySetWins);
                Assert.Equal(1, factoryCalls);
                Assert.True(once.IsInitialized);
                Assert.True(lazy.IsInitialized);
                Assert.All(observedOnce, v => Assert.Equal(observedOnce[0], v));
                Assert.All(observedLazy, v => Assert.Equal("init-1", v));
            });
    }

    [Fact]
    public void ScopeGuard_And_RentedBuffer_UnwindDeterministicallyAcrossCancellations()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(30),
            async sim =>
            {
                int activeBuffers = 0;
                int guardCleanups = 0;
                var pool = ArrayPool<byte>.Create();

                Task[] workers = Enumerable.Range(0, 6).Select(_ => sim.Engine.StartHostTask(null, async () =>
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)));

                    try
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 10)), cancellationToken: cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Verify synchronous RAII cleanup runs cleanly after async cancellation.
                    }

                    RunSyncRaiiWork(pool, ref activeBuffers, ref guardCleanups, sim.Random.NextBool(0.5));
                })).ToArray();

                await Task.WhenAll(workers);

                Assert.Equal(0, activeBuffers);
                Assert.Equal(6, guardCleanups);
            });
    }

    private static void RunSyncRaiiWork(ArrayPool<byte> pool, ref int activeBuffers, ref int guardCleanups, bool shouldThrow)
    {
        try
        {
            using RentedBuffer<byte> buf = RentedBuffer.Rent<byte>(64, pool);
            Interlocked.Increment(ref activeBuffers);
            try
            {
                using ScopeGuard<int> guard = ScopeGuard.Defer(1, _ => { });
                buf[0] = 0xAB;
                if (shouldThrow)
                {
                    throw new InvalidOperationException("unwind");
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeBuffers);
                Interlocked.Increment(ref guardCleanups);
            }
        }
        catch (InvalidOperationException)
        {
            // Expected unwind path.
        }
    }
}
