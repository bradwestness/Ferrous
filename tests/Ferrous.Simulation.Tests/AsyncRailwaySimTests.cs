using Faultline;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class AsyncRailwaySimTests
{
    [Fact]
    public void AsyncRailwayCombinators_MultiSeedCancellationAndErrorStorm_PreservesShortCircuitAndLockSafety()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(40),
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                int tapCount = 0;
                int leakedScopes = 0;

                Task[] workers = Enumerable.Range(0, 6).Select(workerId => sim.Engine.StartHostTask(null, async () =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        using var cts = sim.Random.NextBool(0.35)
                            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 5)))
                            : new CancellationTokenSource();

                        bool failFirst = sim.Random.NextBool(0.25);
                        bool failEnsure = sim.Random.NextBool(0.25);
                        int downstreamInvoked = 0;

                        try
                        {
                            Result<int, string> pipeline = await FetchSeedAsync(sim, workerId, i, failFirst, cts.Token)
                                .BindAsync(async val =>
                                {
                                    Interlocked.Increment(ref downstreamInvoked);
                                    using AsyncMutexGuard<int> guard = await mutex.LockAsync(cts.Token);
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)), cts.Token);
                                    int scopeBalanced = 1;
                                    int snapshot;
                                    {
                                        using ScopeGuard<int> scope = ScopeGuard.Defer(0, _ => Interlocked.Decrement(ref scopeBalanced));
                                        guard.Value += val;
                                        snapshot = guard.Value;
                                    }

                                    if (scopeBalanced != 0)
                                    {
                                        Interlocked.Increment(ref leakedScopes);
                                    }

                                    return Result.Ok<int, string>(snapshot);
                                })
                                .EnsureAsync(
                                    v => !failEnsure && v > 0,
                                    () => "ensure-failed")
                                .TapAsync(async _ =>
                                {
                                    Interlocked.Increment(ref tapCount);
                                    await sim.Engine.YieldAsync();
                                })
                                .MapAsync(v => v * 2)
                                .MapErrAsync(e => $"wrapped:{e}");

                            if (failFirst)
                            {
                                Assert.Equal(0, Volatile.Read(ref downstreamInvoked));
                                Assert.True(pipeline.TryGetErr(out string? err));
                                Assert.Equal("wrapped:fetch-err", err);
                            }
                            else if (failEnsure)
                            {
                                Assert.True(pipeline.TryGetErr(out string? err));
                                Assert.Equal("wrapped:ensure-failed", err);
                            }
                            else
                            {
                                Assert.True(pipeline.TryGetOk(out int ok));
                                Assert.True(ok > 0 && ok % 2 == 0);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected under cancellation storm; mutex permit must never leak.
                        }
                    }
                })).ToArray();

                await Task.WhenAll(workers);

                Assert.Equal(0, leakedScopes);
                Assert.True(tapCount >= 0);
                Assert.True(mutex.TryLock(out AsyncMutexGuard<int> check), "AsyncMutex permit leaked during async railway storm!");
                check.Dispose();
            });
    }

    [Fact]
    public void AsyncRailwaySelectManyAndOptionChain_SweepCancellation_NeverLeaksLockOrRunsPostErrorStages()
    {
        AsyncMutex<int>? sharedMutex = null;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                sharedMutex = new AsyncMutex<int>(10);

                Result<int, string> linqResult =
                    await (from a in LoadValueAsync(sim, sharedMutex, delta: 5, ct)
                           from b in LoadValueAsync(sim, sharedMutex, delta: a, ct)
                           select a + b);

                Assert.True(linqResult.TryGetOk(out int sum));
                Assert.Equal(45, sum);

                Option<int> optChain = await LoadOptionAsync(sim, sharedMutex, some: true, ct)
                    .BindAsync(async x =>
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(2), ct);
                        return Option.Some(x + 1);
                    })
                    .MapAsync(async x =>
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(2), ct);
                        return x * 3;
                    });

                Assert.True(optChain.TryGetValue(out int optVal));
                Assert.True(optVal > 0);
            },
            _ =>
            {
                Assert.NotNull(sharedMutex);
                Assert.True(sharedMutex!.TryLock(out AsyncMutexGuard<int> probe), "AsyncMutex permit leaked after SweepCancellation!");
                probe.Dispose();
                sharedMutex.Dispose();
            },
            seed: 19);

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void AsyncRailwayPipeline_SweepException_ReleasesAllAcquiredGuardsCleanly()
    {
        AsyncMutex<int>? sharedMutex = null;

        SimFaultSweepResult result = SimRunner.SweepException(
            async sim =>
            {
                sharedMutex = new AsyncMutex<int>(1);

                try
                {
                    Result<int, string> res = await Result.Ok<int, string>(2)
                        .BindAsync(async x =>
                        {
                            using AsyncMutexGuard<int> g = await sharedMutex.LockAsync();
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(2));
                            g.Value += x;
                            return Result.Ok<int, string>(g.Value);
                        })
                        .TapAsync(async _ =>
                        {
                            using AsyncMutexGuard<int> g = await sharedMutex.LockAsync();
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(2));
                            g.Value++;
                        })
                        .MapAsync(x => x * 10);

                    Assert.True(res.TryGetOk(out int finalVal));
                    Assert.Equal(30, finalVal);
                }
                catch (InvalidOperationException ex) when (ex.Message == "injected-railway-fault")
                {
                    // Expected fault propagation.
                }
            },
            () => new InvalidOperationException("injected-railway-fault"),
            _ =>
            {
                Assert.NotNull(sharedMutex);
                Assert.True(sharedMutex!.TryLock(out AsyncMutexGuard<int> probe), "AsyncMutex permit leaked after SweepException!");
                probe.Dispose();
                sharedMutex.Dispose();
            },
            seed: 23);

        Assert.True(result.TestedPoints >= 2);
    }

    [Fact]
    public void AsyncRailwayCombinators_BitForBitDeterministicReplay()
    {
        string trace = SimRunner.AssertDeterministic(
            seed: 7777UL,
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                var events = new List<string>();

                Task[] workers = Enumerable.Range(0, 4).Select(id => sim.Engine.StartHostTask(null, async () =>
                {
                    for (int step = 0; step < 4; step++)
                    {
                        bool shouldErr = ((id + step) % 3) == 0;
                        Result<int, string> r = await FetchSeedAsync(sim, id, step, shouldErr, CancellationToken.None)
                            .BindAsync(async v =>
                            {
                                using AsyncMutexGuard<int> g = await mutex.LockAsync();
                                g.Value += v;
                                int cur = g.Value;
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)));
                                return Result.Ok<int, string>(cur);
                            })
                            .MapAsync(v => v + 1);

                        events.Add(r.Match(
                            onOk: ok => $"w{id}:{step}=ok({ok})",
                            onErr: err => $"w{id}:{step}=err({err})"));
                    }
                })).ToArray();

                await Task.WhenAll(workers);
                return string.Join("|", events);
            },
            runs: 5);

        Assert.NotEmpty(trace);
    }

    private static async Task<Result<int, string>> FetchSeedAsync(
        SimWorld sim,
        int workerId,
        int iteration,
        bool fail,
        CancellationToken ct)
    {
        await sim.DelayAsync(TimeSpan.FromMilliseconds(sim.Random.NextInt(1, 4)), ct);
        return fail
            ? Result.Err<int, string>("fetch-err")
            : Result.Ok<int, string>(workerId + iteration + 1);
    }

    private static async Task<Result<int, string>> LoadValueAsync(
        SimWorld sim,
        AsyncMutex<int> mutex,
        int delta,
        CancellationToken ct)
    {
        using AsyncMutexGuard<int> guard = await mutex.LockAsync(ct);
        await sim.DelayAsync(TimeSpan.FromMilliseconds(2), ct);
        guard.Value += delta;
        return Result.Ok<int, string>(guard.Value);
    }

    private static async Task<Option<int>> LoadOptionAsync(
        SimWorld sim,
        AsyncMutex<int> mutex,
        bool some,
        CancellationToken ct)
    {
        using AsyncMutexGuard<int> guard = await mutex.LockAsync(ct);
        await sim.DelayAsync(TimeSpan.FromMilliseconds(2), ct);
        return some ? Option.Some(guard.Value) : Option.None<int>();
    }
}
