using System.Net;
using System.Text;
using Faultline;
using Faultline.Network;
using Faultline.Testing;
using Ferrous.Concurrency;
using Ferrous.Guard;
using Ferrous.Http;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Simulation.Tests;

/// <summary>
/// Adversarial Faultline 1.6.0 torture tests using synchronous preemption-point injection,
/// bounded-preemption schedule exploration (<see cref="SimRunner.ExploreSchedules"/>),
/// per-await cancellation/exception sweeps (<see cref="SimRunner.SweepCancellation"/> /
/// <see cref="SimRunner.SweepException"/>), liveness assertions (<see cref="SimWorld.AssertProgressAsync"/>),
/// and chaos profiles (<see cref="SimChaosProfiles"/>) to hunt subtle concurrency, cancellation,
/// and network edge-case bugs in Ferrous primitives.
/// </summary>
public sealed class AdversarialFaultlineTests
{
    private sealed record StatusPayload(string Status, int Seq);

    [Fact]
    public void Rewriter_AllTargetAssembliesAreRewritten()
    {
        SimWorld.AssertAssemblyRewritten(typeof(Instant).Assembly);
        SimWorld.AssertAssemblyRewritten(typeof(AsyncMutex<>).Assembly);
        SimWorld.AssertAssemblyRewritten(typeof(FerrousHttpClientExtensions).Assembly);
        SimWorld.AssertAssemblyRewritten(typeof(AdversarialFaultlineTests).Assembly);
    }

    [Fact]
    public void TaskScope_RunAsync_SweepCancellation_AlwaysHonorsParentCancelAndLeaksZeroChildren()
    {
        int activeChildren = 0;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                activeChildren = 0;
                await TaskScope.RunAsync(async scope =>
                {
                    _ = scope.Spawn(async childCt =>
                    {
                        Interlocked.Increment(ref activeChildren);
                        try
                        {
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: childCt);
                            _ = scope.Spawn<int>(async grandCt =>
                            {
                                Interlocked.Increment(ref activeChildren);
                                try
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: grandCt);
                                    return 7;
                                }
                                finally
                                {
                                    Interlocked.Decrement(ref activeChildren);
                                }
                            });
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: childCt);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeChildren);
                        }
                    });

                    await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: scope.Token);
                }, ct);
            },
            (_, ctx) =>
            {
                Assert.Equal(0, Volatile.Read(ref activeChildren));
                if (ctx.FaultInjected)
                {
                    Assert.True(
                        ctx.ScenarioCanceled,
                        $"Parent cancellation injected at await point {ctx.FaultPoint} ({ctx.AwaitSite}) was silently swallowed by TaskScope.RunAsync.");
                }
            },
            new SimFaultSweepOptions
            {
                Seed = 1,
                AllowScenarioCancellation = true,
                RequireMatchingCancellationToken = true,
            });

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void TaskScope_SpawnAfterWaitAllAsync_DisposeAsyncCancelsInsteadOfHanging()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                int activeChildren = 0;

                Task work = sim.Engine.StartHostTask(null, async () =>
                {
                    await using var scope = new TaskScope();
                    _ = scope.Spawn(async ct =>
                    {
                        await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: ct);
                    });

                    await scope.WaitAllAsync();

                    // Spawn another long-running child AFTER WaitAllAsync(), then exit without calling WaitAllAsync() again.
                    // DisposeAsync() must cancel this unawaited child rather than hanging until it finishes naturally.
                    _ = scope.Spawn(async ct =>
                    {
                        Interlocked.Increment(ref activeChildren);
                        try
                        {
                            await sim.DelayAsync(TimeSpan.FromHours(1), cancellationToken: ct);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeChildren);
                        }
                    });

                    await sim.DelayAsync(TimeSpan.FromMilliseconds(2));
                });

                await sim.AssertProgressAsync(
                    work,
                    within: TimeSpan.FromSeconds(5),
                    description: "TaskScope.DisposeAsync must cancel children spawned after an earlier WaitAllAsync()");

                Assert.Equal(0, Volatile.Read(ref activeChildren));
            });
    }

    [Fact]
    public void TaskScope_SweepException_AtEveryAwait_ZeroLeakedChildren()
    {
        int activeChildren = 0;

        SimFaultSweepResult result = SimRunner.SweepException(
            async sim =>
            {
                activeChildren = 0;
                try
                {
                    await TaskScope.RunAsync(async scope =>
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            _ = scope.Spawn(async ct =>
                            {
                                Interlocked.Increment(ref activeChildren);
                                try
                                {
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: ct);
                                    await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: ct);
                                }
                                finally
                                {
                                    Interlocked.Decrement(ref activeChildren);
                                }
                            });
                        }

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: scope.Token);
                    });
                }
                catch (InvalidOperationException ex) when (ex.Message == "injected-sweep-fault")
                {
                    // Expected fault propagation.
                }
            },
            () => new InvalidOperationException("injected-sweep-fault"),
            _ => Assert.Equal(0, Volatile.Read(ref activeChildren)),
            seed: 7);

        Assert.True(result.TestedPoints >= 3);
    }

    [Fact]
    public void TaskScope_ExploreSchedules_ConcurrentSpawnCancelAndDispose_ZeroLeakedChildren()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                var scope = new TaskScope();
                int activeChildren = 0;

                Task t1 = sim.Engine.StartHostTask(null, async () =>
                {
                    try
                    {
                        _ = scope.Spawn(async ct =>
                        {
                            Interlocked.Increment(ref activeChildren);
                            try
                            {
                                await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: ct);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref activeChildren);
                            }
                        });
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    await sim.Engine.YieldAsync();
                });

                Task t2 = sim.Engine.StartHostTask(null, async () =>
                {
                    scope.Cancel();
                    await scope.DisposeAsync();
                    Assert.Equal(0, Volatile.Read(ref activeChildren));
                });

                Task t3 = sim.Engine.StartHostTask(null, async () =>
                {
                    await scope.DisposeAsync();
                    Assert.Equal(0, Volatile.Read(ref activeChildren));
                });

                await Task.WhenAll(t1, t2, t3);
                Assert.Equal(0, Volatile.Read(ref activeChildren));
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = 250,
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void AsyncMutex_StaleCopiedGuardDispose_DoesNotReleaseAnotherHoldersLock()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);

                AsyncMutexGuard<int> first = await mutex.LockAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncMutexGuard<int> staleCopy = first;
#pragma warning restore FE0205
                first.Dispose();

                // Second caller now legitimately owns the mutex.
                using AsyncMutexGuard<int> second = await mutex.LockAsync();
                second.Value = 1;

                // Disposing the stale copy of the first guard MUST NOT release 'second's lock!
                staleCopy.Dispose();

                Assert.False(
                    mutex.TryLock(out AsyncMutexGuard<int> intruder),
                    "Stale copied AsyncMutexGuard.Dispose() released another holder's active lock!");

                if (intruder is { } _)
                {
                    intruder.Dispose();
                }

                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void AsyncMutex_SweepCancellation_NeverLeaksLockPermit()
    {
        AsyncMutex<int>? sharedMutex = null;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                sharedMutex = new AsyncMutex<int>(0);
                using AsyncMutexGuard<int> holder = await sharedMutex.LockAsync(CancellationToken.None);

                Task releaser = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: CancellationToken.None);
                    holder.Dispose();
                });

                try
                {
                    using AsyncMutexGuard<int> waiter = await sharedMutex.LockAsync(ct);
                    waiter.Value++;
                    await sim.DelayAsync(TimeSpan.FromMilliseconds(5), cancellationToken: ct);
                }
                finally
                {
                    await releaser;
                }
            },
            _ =>
            {
                Assert.NotNull(sharedMutex);
                Assert.True(sharedMutex!.TryLock(out AsyncMutexGuard<int> probe), "AsyncMutex permit was leaked after cancellation!");
                probe.Dispose();
                sharedMutex.Dispose();
            },
            seed: 3);

        Assert.True(result.TestedPoints >= 2);
    }

    [Fact]
    public void AsyncMutex_ExploreSchedules_SimultaneousAcquireCancelReleaseAndDispose()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                int active = 0;

                AsyncMutexGuard<int> initial = await mutex.LockAsync();
                using var cts = new CancellationTokenSource();

                Task waiter = sim.Engine.StartHostTask(null, async () =>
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

                Task canceler = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.Engine.YieldAsync();
                    cts.Cancel();
                });

                Task releaser = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.Engine.YieldAsync();
                    initial.Dispose();
                });

                await Task.WhenAll(waiter, canceler, releaser);

                Assert.Equal(0, active);
                Assert.True(mutex.TryLock(out AsyncMutexGuard<int> finalGuard));
                finalGuard.Dispose();
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = 250,
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void AsyncRwLock_StaleCopiedGuards_DoNotBreakExclusionOrCorruptReaderCount()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(10);

                // Case 1: Stale write guard must not release a subsequent writer's lock.
                AsyncWriteGuard<int> w1 = await rw.WriteAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncWriteGuard<int> staleWrite = w1;
#pragma warning restore FE0205
                w1.Dispose();

                using (AsyncWriteGuard<int> w2 = await rw.WriteAsync())
                {
                    staleWrite.Dispose();

                    // A concurrent reader must still be blocked while w2 holds the write lock!
                    ValueTask<AsyncReadGuard<int>> pendingRead = rw.ReadAsync();
                    Assert.False(
                        pendingRead.IsCompleted,
                        "Stale copied AsyncWriteGuard.Dispose() released another writer's exclusive lock!");

                    w2.Dispose();
                    using AsyncReadGuard<int> r = await pendingRead;
                    Assert.Equal(10, r.Value);
                }

                // Case 2: Stale read guard must not decrement another active reader's count to zero (cross-batch).
                AsyncReadGuard<int> r1 = await rw.ReadAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncReadGuard<int> staleRead = r1;
#pragma warning restore FE0205
                r1.Dispose();

                using (AsyncReadGuard<int> r2 = await rw.ReadAsync())
                {
                    staleRead.Dispose();

                    ValueTask<AsyncWriteGuard<int>> pendingWrite = rw.WriteAsync();
                    Assert.False(
                        pendingWrite.IsCompleted,
                        "Stale copied AsyncReadGuard.Dispose() decremented another active reader's count and allowed a concurrent writer!");

                    r2.Dispose();
                    using AsyncWriteGuard<int> wFinal = await pendingWrite;
                    wFinal.Value = 20;
                }

                // Case 3: Same-batch concurrent readers — stale copy of rA disposed while rB is still active!
                AsyncReadGuard<int> rA = await rw.ReadAsync();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied guards
                AsyncReadGuard<int> staleRA = rA;
#pragma warning restore FE0205
                using AsyncReadGuard<int> rB = await rw.ReadAsync();
                rA.Dispose();
                staleRA.Dispose();

                ValueTask<AsyncWriteGuard<int>> blockedByRB = rw.WriteAsync();
                Assert.False(
                    blockedByRB.IsCompleted,
                    "Stale copied AsyncReadGuard.Dispose() in the same read batch decremented rB's count!");

                rB.Dispose();
                using AsyncWriteGuard<int> wAfterRB = await blockedByRB;
                wAfterRB.Value = 30;

                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void SyncGuards_StaleCopiedRefStructDispose_DoesNotBreakMutexOrRwLock()
    {
        var mutex = new Mutex<int>(1);
        MutexGuard<int> m1 = mutex.Lock();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied sync ref struct guards
        MutexGuard<int> m1Copy = m1;
#pragma warning restore FE0205
        m1.Dispose();

        // Acquire again and ensure disposing stale copy does NOT release m2 or throw SynchronizationLockException.
        using (MutexGuard<int> m2 = mutex.Lock())
        {
            m1Copy.Dispose();
            m2.Value = 2;
        }

        Assert.Equal(2, mutex.WithLock(static v => v));

        using var rw = new RwLock<int>(10);
        WriteGuard<int> w1 = rw.Write();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied sync ref struct guards
        WriteGuard<int> w1Copy = w1;
#pragma warning restore FE0205
        w1.Dispose();

        using (WriteGuard<int> w2 = rw.Write())
        {
            w1Copy.Dispose();
            w2.Value = 20;
        }

        ReadGuard<int> r1 = rw.Read();
#pragma warning disable FE0205 // Intentionally testing runtime token defense against copied sync ref struct guards
        ReadGuard<int> r1Copy = r1;
#pragma warning restore FE0205
        r1.Dispose();

        using (ReadGuard<int> r2 = rw.Read())
        {
            r1Copy.Dispose();
            Assert.Equal(20, r2.Value);
        }

        using WriteGuard<int> wFinal = rw.Write();
        wFinal.Value = 30;
    }

    [Fact]
    public void AsyncLocks_ManyCanceledWaitersWhileHeld_UnlinkImmediatelyAndStayHealthy()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(5),
            async sim =>
            {
                using var mutex = new AsyncMutex<int>(0);
                using AsyncMutexGuard<int> held = await mutex.LockAsync();

                for (int i = 0; i < 200; i++)
                {
                    using var cts = new CancellationTokenSource();
                    ValueTask<AsyncMutexGuard<int>> pending = mutex.LockAsync(cts.Token);
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    {
                        using AsyncMutexGuard<int> g = await pending;
                        _ = g.Value;
                    });
                }

                held.Dispose();
                Assert.True(mutex.TryLock(out AsyncMutexGuard<int> after));
                after.Dispose();

                using var rw = new AsyncRwLock<int>(0);
                using AsyncWriteGuard<int> heldWrite = await rw.WriteAsync();

                for (int i = 0; i < 200; i++)
                {
                    using var cts = new CancellationTokenSource();
                    ValueTask<AsyncReadGuard<int>> pending = rw.ReadAsync(cts.Token);
                    cts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    {
                        using AsyncReadGuard<int> g = await pending;
                        _ = g.Value;
                    });
                }

                heldWrite.Dispose();
                using AsyncWriteGuard<int> afterWrite = await rw.WriteAsync();
                afterWrite.Value = 1;
                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void AsyncRwLock_WriterFairnessLiveness_BoundedProgressUnderContinuousReaders()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(0);
                using var stopReaders = new CancellationTokenSource();
                int writesCompleted = 0;

                Task readerFlood = sim.Engine.StartHostTask(null, async () =>
                {
                    while (!stopReaders.Token.IsCancellationRequested)
                    {
                        try
                        {
                            using AsyncReadGuard<int> r = await rw.ReadAsync(stopReaders.Token);
                            _ = r.Value;
                            await sim.DelayAsync(TimeSpan.FromMilliseconds(2), cancellationToken: stopReaders.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                });

                await sim.DelayAsync(TimeSpan.FromMilliseconds(1));

                Task writeWork = sim.Engine.StartHostTask(null, async () =>
                {
                    using AsyncWriteGuard<int> w = await rw.WriteAsync();
                    w.Value++;
                    Interlocked.Increment(ref writesCompleted);
                });

                await sim.AssertProgressAsync(
                    writeWork,
                    within: TimeSpan.FromSeconds(1),
                    description: "Queued writer must not be starved by continuous readers");

                stopReaders.Cancel();
                await readerFlood;
                Assert.Equal(1, writesCompleted);
            });
    }

    [Fact]
    public void AsyncRwLock_ExploreSchedules_ConcurrentReadWriteCancelAndDispose()
    {
        SimScheduleExplorationResult result = SimRunner.ExploreSchedules(
            async sim =>
            {
                using var rw = new AsyncRwLock<int>(0);
                int activeReaders = 0;
                int activeWriters = 0;
                AsyncReadGuard<int> initial = await rw.ReadAsync();
                using var writerCts = new CancellationTokenSource();

                Task writer = sim.Engine.StartHostTask(null, async () =>
                {
                    try
                    {
                        using AsyncWriteGuard<int> w = await rw.WriteAsync(writerCts.Token);
                        Assert.Equal(1, Interlocked.Increment(ref activeWriters));
                        Assert.Equal(0, Volatile.Read(ref activeReaders));
                        w.Value++;
                        await sim.Engine.YieldAsync();
                        Interlocked.Decrement(ref activeWriters);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });

                Task queuedReader = sim.Engine.StartHostTask(null, async () =>
                {
                    using AsyncReadGuard<int> r = await rw.ReadAsync();
                    Interlocked.Increment(ref activeReaders);
                    Assert.Equal(0, Volatile.Read(ref activeWriters));
                    await sim.Engine.YieldAsync();
                    Interlocked.Decrement(ref activeReaders);
                });

                Task cancelAndRelease = sim.Engine.StartHostTask(null, async () =>
                {
                    await sim.Engine.YieldAsync();
                    writerCts.Cancel();
                    initial.Dispose();
                });

                await Task.WhenAll(writer, queuedReader, cancelAndRelease);

                Assert.Equal(0, activeReaders);
                Assert.Equal(0, activeWriters);

                using AsyncWriteGuard<int> probe = await rw.WriteAsync();
                probe.Value++;
            },
            new SimScheduleExplorationOptions
            {
                Strategy = SimScheduleExplorationStrategy.Hybrid,
                PctBugDepth = 3,
                MaxPreemptions = 2,
                MaxSchedules = 250,
            });

        Assert.True(result.SchedulesExplored > 1);
    }

    [Fact]
    public void TypedChannel_ReceiveAllAsync_HonorsCancellationBetweenBufferedItemsWithoutStealing()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                (ChannelSender<int> tx, ChannelReceiver<int> rx) = TypedChannel.CreateBounded<int>(capacity: 10);
                for (int i = 1; i <= 10; i++)
                {
                    Assert.True(tx.TrySend(i));
                }

                using var cts = new CancellationTokenSource();
                var consumed = new List<int>();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (int item in rx.ReceiveAllAsync(cts.Token))
                    {
                        consumed.Add(item);
                        if (consumed.Count == 1)
                        {
                            cts.Cancel();
                        }
                    }
                });

                // Must have stopped after the first item and left all 9 remaining items intact for other consumers!
                Assert.Single(consumed);
                Assert.Equal(1, consumed[0]);

                int remaining = 0;
                while (rx.TryReceive(out _))
                {
                    remaining++;
                }

                Assert.Equal(9, remaining);
                tx.Complete();
                await sim.Engine.YieldAsync();
            });
    }

    [Fact]
    public void FerrousHttp_NonJsonContentTypeAndBaseOperationCanceledException_ReturnTypedHttpErrors()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(10),
            async sim =>
            {
                sim.AddHost("proxy", async host =>
                {
                    using SimListener listener = host.Listen(80);
                    while (!host.ShutdownToken.IsCancellationRequested)
                    {
                        SimStream conn;
                        try
                        {
                            conn = await listener.AcceptAsync(host.ShutdownToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        _ = sim.Engine.StartHostTask(host, async () =>
                        {
                            using (conn)
                            {
                                byte[] buf = new byte[512];
                                int read = await conn.ReadAsync(buf, host.ShutdownToken);
                                if (read == 0)
                                {
                                    return;
                                }

                                // Captive portal / reverse proxy returning 200 OK with HTML or bogus charset instead of valid JSON.
                                string req = Encoding.ASCII.GetString(buf, 0, read);
                                byte[] response;
                                if (req.Contains("/bad-charset", StringComparison.Ordinal))
                                {
                                    const string body = "{\"status\":\"ok\",\"seq\":1}";
                                    response = Encoding.UTF8.GetBytes(
                                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=bogus-encoding-xyz\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                                }
                                else if (req.Contains("/error-bad-charset", StringComparison.Ordinal))
                                {
                                    const string body = "backend exploded";
                                    response = Encoding.UTF8.GetBytes(
                                        $"HTTP/1.1 503 Service Unavailable\r\nContent-Type: text/plain; charset=bogus-encoding-xyz\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                                }
                                else
                                {
                                    const string html = "<html><body>Maintenance</body></html>";
                                    response = Encoding.UTF8.GetBytes(
                                        $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n{html}");
                                }

                                await conn.WriteAsync(response, host.ShutdownToken);
                            }
                        });
                    }
                });

                sim.AddHost("client", async _ =>
                {
                    using var client = new HttpClient(new SimHttpMessageHandler(sim));
                    Result<StatusPayload, HttpError> htmlRes = await client.GetResultAsync<StatusPayload>("http://proxy/status");
                    Assert.True(htmlRes.TryGetErr(out HttpError htmlErr));
                    Assert.True(htmlErr.IsDeserializationError);

                    // Invalid charset in Content-Type on 200 OK must return DeserializationError, NOT throw InvalidOperationException!
                    Result<StatusPayload, HttpError> badCharsetJson = await client.GetResultAsync<StatusPayload>("http://proxy/bad-charset");
                    Assert.True(badCharsetJson.TryGetErr(out HttpError badCharsetErr));
                    Assert.True(badCharsetErr.IsDeserializationError);

                    // Invalid charset in Content-Type on 200 OK string read must also return DeserializationError!
                    Result<string, HttpError> badCharsetStr = await client.GetStringResultAsync("http://proxy/bad-charset");
                    Assert.True(badCharsetStr.TryGetErr(out HttpError badCharsetStrErr));
                    Assert.True(badCharsetStrErr.IsDeserializationError);

                    // Invalid charset on 503 error body must still return HttpStatus(503) or DeserializationError, never crash!
                    Result<string, HttpError> errBadCharset = await client.GetStringResultAsync("http://proxy/error-bad-charset");
                    Assert.True(errBadCharset.TryGetErr(out HttpError errBadCharsetVal));
                    Assert.True(errBadCharsetVal.IsHttpStatus || errBadCharsetVal.IsDeserializationError);

                    // Raw OperationCanceledException (not TaskCanceledException) from content read
                    // when the caller's CancellationToken was NOT canceled must map to HttpError.Timeout.
                    using var baseOceClient = new HttpClient(new FaultingContentHandler(() => new OperationCanceledException("internal timeout")));
                    Result<string, HttpError> oceRes = await baseOceClient.GetStringResultAsync("http://proxy/status");
                    Assert.True(oceRes.TryGetErr(out HttpError oceErr));
                    Assert.True(oceErr.IsTimeout);
                });

                await sim.DelayAsync(TimeSpan.FromSeconds(2));
            });
    }

    [Fact]
    public void FerrousHttp_SweepCancellation_OverSimNetwork_PropagatesCallerCancel()
    {
        bool completedOk = false;
        int canceledPasses = 0;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                completedOk = false;
                sim.AddHost("api", async host =>
                {
                    using SimListener listener = host.Listen(80);
                    while (!host.ShutdownToken.IsCancellationRequested)
                    {
                        SimStream conn;
                        try
                        {
                            conn = await listener.AcceptAsync(host.ShutdownToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        _ = sim.Engine.StartHostTask(host, async () =>
                        {
                            using (conn)
                            {
                                byte[] buf = new byte[512];
                                int read = await conn.ReadAsync(buf, host.ShutdownToken);
                                if (read == 0)
                                {
                                    return;
                                }

                                await sim.DelayAsync(TimeSpan.FromMilliseconds(10), cancellationToken: host.ShutdownToken);
                                const string body = "{\"status\":\"ok\",\"seq\":1}";
                                byte[] payload = Encoding.UTF8.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                                await conn.WriteAsync(payload, host.ShutdownToken);
                            }
                        });
                    }
                });

                SimHost clientHost = sim.AddHost("client", static _ => Task.CompletedTask);
                await sim.Engine.YieldAsync();

                await sim.Engine.StartHostTask(clientHost, async () =>
                {
                    using var client = new HttpClient(new SimHttpMessageHandler(sim));
                    Result<StatusPayload, HttpError> res = await client.GetResultAsync<StatusPayload>("http://api/slow", cancellationToken: ct);
                    Assert.True(res.IsOk, "Caller cancellation must propagate as OperationCanceledException, never as an HttpError.");
                    completedOk = true;
                });
            },
            (_, ctx) =>
            {
                if (ctx.FaultInjected && !completedOk)
                {
                    Assert.True(ctx.ScenarioCanceled, $"Caller cancellation was swallowed at await point {ctx.FaultPoint}!");
                    canceledPasses++;
                }
            },
            new SimFaultSweepOptions
            {
                Seed = 5,
                AllowScenarioCancellation = true,
                RequireMatchingCancellationToken = true,
            });

        Assert.True(result.TestedPoints >= 2);
        Assert.True(canceledPasses >= 1);
    }

    [Fact]
    public void FerrousHttp_RollingRestartsChaosProfile_NeverThrowsUnhandledAndRecovers()
    {
        SimFaultSchedule round1 = SimChaosProfiles.RollingRestarts(
            ["api"],
            startAt: TimeSpan.FromMilliseconds(50),
            downtime: TimeSpan.FromMilliseconds(100),
            intervalBetweenHosts: TimeSpan.FromMilliseconds(50));
        SimFaultSchedule schedule = SimFaultSchedule.Combine(round1, round1.ShiftBy(TimeSpan.FromMilliseconds(220)));

        SimRunner.ExploreWithSchedule(
            seedCount: SimConfig.Seeds(15),
            schedule,
            async (sim, faults) =>
            {
                int seq = 0;
                sim.AddHost("api", async host =>
                {
                    using SimListener listener = host.Listen(80);
                    while (!host.ShutdownToken.IsCancellationRequested)
                    {
                        SimStream conn;
                        try
                        {
                            conn = await listener.AcceptAsync(host.ShutdownToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        _ = sim.Engine.StartHostTask(host, async () =>
                        {
                            using (conn)
                            {
                                byte[] buf = new byte[512];
                                int read = await conn.ReadAsync(buf, host.ShutdownToken);
                                if (read == 0)
                                {
                                    return;
                                }

                                int current = Interlocked.Increment(ref seq);
                                string body = $"{{\"status\":\"ok\",\"seq\":{current}}}";
                                byte[] payload = Encoding.UTF8.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                                await conn.WriteAsync(payload, host.ShutdownToken);
                            }
                        });
                    }
                });

                int successes = 0;
                int errors = 0;

                sim.AddHost("caller", async _ =>
                {
                    using var client = new HttpClient(new SimHttpMessageHandler(sim))
                    {
                        Timeout = TimeSpan.FromMilliseconds(150),
                    };

                    for (int i = 0; i < 12; i++)
                    {
                        Result<StatusPayload, HttpError> res = await client.GetResultAsync<StatusPayload>("http://api/ping");
                        if (res.IsOk)
                        {
                            successes++;
                        }
                        else
                        {
                            errors++;
                        }

                        await sim.DelayAsync(TimeSpan.FromMilliseconds(40));
                    }
                });

                Task faultRunner = faults.ExecuteAsync(sim);
                await sim.DelayAsync(TimeSpan.FromSeconds(2));
                await faultRunner;

                Assert.True(successes > 0, "Expected requests to succeed before and after rolling restarts.");
                Assert.True(errors > 0, "Expected rolling restarts to inject observable HttpError failures.");
            });
    }

    private sealed class FaultingContentHandler(Func<Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new RawThrowingContent(exceptionFactory),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class RawThrowingContent(Func<Exception> exceptionFactory) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(exceptionFactory());

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromException<Stream>(exceptionFactory());

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
