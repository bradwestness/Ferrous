using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class TaskScopeSimTests
{
    [Fact]
    public void TaskScope_MultiSeed_DynamicSpawnFailureAndCancellation_ZeroLeakedChildren()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(50),
            async sim =>
            {
                int activeChildren = 0;
                int completedOrCleaned = 0;
                bool shouldFault = sim.Random.NextBool(0.6);
                bool cancelParent = sim.Random.NextBool(0.3);

                using var parentCts = cancelParent
                    ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(3, 12)))
                    : new CancellationTokenSource();

                try
                {
                    await TaskScope.RunAsync(async scope =>
                    {
                        for (int i = 0; i < 5; i++)
                        {
                            int childId = i;
                            _ = scope.Spawn(async ct =>
                            {
                                Interlocked.Increment(ref activeChildren);
                                try
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 10)), cancellationToken: ct);

                                    if (childId == 0 && sim.Random.NextBool(0.5))
                                    {
                                        // Dynamically spawn a grandchild while parent scope is active.
                                        _ = scope.Spawn<int>(async grandCt =>
                                        {
                                            Interlocked.Increment(ref activeChildren);
                                            try
                                            {
                                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 8)), cancellationToken: grandCt);
                                                return 42;
                                            }
                                            finally
                                            {
                                                Interlocked.Decrement(ref activeChildren);
                                                Interlocked.Increment(ref completedOrCleaned);
                                            }
                                        });
                                    }

                                    if (shouldFault && childId == 2)
                                    {
                                        throw new InvalidOperationException("Simulated child fault");
                                    }

                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(2, 15)), cancellationToken: ct);
                                }
                                finally
                                {
                                    Interlocked.Decrement(ref activeChildren);
                                    Interlocked.Increment(ref completedOrCleaned);
                                }
                            });
                        }

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)));
                    }, parentCts.Token);
                }
                catch (InvalidOperationException ex) when (ex.Message == "Simulated child fault")
                {
                    // Expected when the faulting child ran before cancellation.
                }
                catch (OperationCanceledException)
                {
                    // Expected when parent cancellation fires.
                }

                // Core structured concurrency invariant: ZERO children may still be running after scope exit!
                Assert.Equal(0, Volatile.Read(ref activeChildren));
                Assert.True(completedOrCleaned > 0);
            });
    }

    [Fact]
    public void TaskScope_ConcurrentDisposeAsync_BothCallersWaitForFullDrain()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(25),
            async sim =>
            {
                var scope = new TaskScope();
                int activeChildren = 0;
                int prematureReturns = 0;

                _ = scope.Spawn(async ct =>
                {
                    Interlocked.Increment(ref activeChildren);
                    try
                    {
                        try
                        {
                            await sim.DelayAsync(TimeSpan.FromSeconds(10), cancellationToken: ct);
                        }
                        catch (OperationCanceledException)
                        {
                            // Simulate non-trivial async teardown work during cancellation cleanup.
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(20), cancellationToken: CancellationToken.None);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeChildren);
                    }
                });

                await sim.DelayAsync(TimeSpan.FromMilliseconds(2));

                Task dispose1 = sim.Engine.StartHostTask(null, async () =>
                {
                    await scope.DisposeAsync();
                    if (Volatile.Read(ref activeChildren) != 0)
                    {
                        Interlocked.Increment(ref prematureReturns);
                    }
                });

                Task dispose2 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(0, 5)));
                    await scope.DisposeAsync();
                    if (Volatile.Read(ref activeChildren) != 0)
                    {
                        Interlocked.Increment(ref prematureReturns);
                    }
                });

                await Task.WhenAll(dispose1, dispose2);

                Assert.Equal(0, Volatile.Read(ref activeChildren));
                Assert.Equal(0, prematureReturns);
            });
    }

    [Fact]
    public void TaskScope_ConcurrentDisposeAsyncWithFaultedChild_BothCallersWaitAndObserveFault()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(15),
            async sim =>
            {
                var scope = new TaskScope();
                int activeChildren = 0;

                _ = scope.Spawn(async _ =>
                {
                    Interlocked.Increment(ref activeChildren);
                    try
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: CancellationToken.None);
                        throw new InvalidOperationException("drain-fault");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeChildren);
                    }
                });

                Task d1 = sim.Engine.StartHostTask(null, async () =>
                {
                    InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await scope.DisposeAsync());
                    Assert.Equal("drain-fault", ex.Message);
                    Assert.Equal(0, Volatile.Read(ref activeChildren));
                });

                Task d2 = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                    InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await scope.DisposeAsync());
                    Assert.Equal("drain-fault", ex.Message);
                    Assert.Equal(0, Volatile.Read(ref activeChildren));
                });

                await Task.WhenAll(d1, d2);
                Assert.Equal(0, Volatile.Read(ref activeChildren));
            });
    }

    [Fact]
    public void TaskScope_RunAsync_BodyExceptionNotSwallowedByChildFaultInDisposeAsync()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(15),
            async sim =>
            {
                var childFaulted = new TaskCompletionSource();

                Exception ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
                {
                    await TaskScope.RunAsync(async scope =>
                    {
                        _ = scope.Spawn(async _ =>
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(1), cancellationToken: CancellationToken.None);
                            childFaulted.TrySetResult();
                            throw new InvalidOperationException("child failure");
                        });

                        await childFaulted.Task;
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(2));
                        throw new ArgumentException("body failure");
                    });
                });

                Assert.Contains("body failure", ex.Message, StringComparison.Ordinal);
            });
    }

    [Fact]
    public void TaskScope_UnrelatedChildCancellation_DoesNotGetSwallowedAsScopeCancel()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                using var unrelatedCts = new CancellationTokenSource();

                await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                {
                    await TaskScope.RunAsync(async scope =>
                    {
                        _ = scope.Spawn(async _ =>
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(2), cancellationToken: CancellationToken.None);
                            unrelatedCts.Cancel();
                            unrelatedCts.Token.ThrowIfCancellationRequested();
                        });

                        _ = scope.Spawn(async ct =>
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: ct);
                        });

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(1));
                    });
                });
            });
    }

    [Fact]
    public void TaskScope_BitForBitDeterministicReplay_AcrossRepeatedRuns()
    {
        string trace = SimRunner.AssertDeterministic(
            seed: 7331UL,
            async sim =>
            {
                var events = new List<string>();
                await TaskScope.RunAsync(async scope =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int id = i;
                        _ = scope.Spawn(async ct =>
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 6)), cancellationToken: ct);
                            events.Add($"c{id}@{sim.Engine.Elapsed.TotalMilliseconds:F0}");
                        });
                    }

                    await sim.DelayAsync(TimeSpan.FromMilliseconds(2));
                });

                return string.Join("|", events);
            },
            runs: 5);

        Assert.NotEmpty(trace);
    }
}
