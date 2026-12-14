using Ferrous.Concurrency;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class PooledAsyncLockWaiterTests
{
    [Fact]
    public void AsyncMutex_ContendedSteadyState_ZeroAllocationsPerHandoff()
    {
        using var mutex = new AsyncMutex<int>(0);

        // Warm up one pooled waiter node before measurement.
        {
            using AsyncMutexGuard<int> warmHolder = ConsumeCompleted(mutex.LockAsync());
            ValueTask<AsyncMutexGuard<int>> warmWaiter = mutex.LockAsync();
            warmHolder.Dispose();
            using AsyncMutexGuard<int> acquired = ConsumeCompleted(warmWaiter);
            acquired.Value++;
        }

        AllocAssert.PerOperation(
            () =>
            {
                using AsyncMutexGuard<int> holder = ConsumeCompleted(mutex.LockAsync());
                ValueTask<AsyncMutexGuard<int>> contended = mutex.LockAsync();
                holder.Dispose();
                using AsyncMutexGuard<int> next = ConsumeCompleted(contended);
                next.Value++;
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 8);

        using AsyncMutexGuard<int> finalGuard = ConsumeCompleted(mutex.LockAsync());
        Assert.True(finalGuard.Value >= 1001);
    }

    [Fact]
    public void AsyncRwLock_ContendedReadAndWriteSteadyState_ZeroAllocationsPerHandoff()
    {
        using var rw = new AsyncRwLock<int>(0);

        // Warm up read and write waiter pools and multi-reader token table.
        {
            using AsyncWriteGuard<int> warmWrite = ConsumeCompleted(rw.WriteAsync());
            ValueTask<AsyncReadGuard<int>> r1 = rw.ReadAsync();
            ValueTask<AsyncReadGuard<int>> r2 = rw.ReadAsync();
            warmWrite.Dispose();
            using AsyncReadGuard<int> rg1 = ConsumeCompleted(r1);
            using AsyncReadGuard<int> rg2 = ConsumeCompleted(r2);
            ValueTask<AsyncWriteGuard<int>> nextWrite = rw.WriteAsync();
            rg1.Dispose();
            rg2.Dispose();
            using AsyncWriteGuard<int> wg = ConsumeCompleted(nextWrite);
            wg.Value++;
        }

        // Write -> 2 concurrent Readers -> Write contended cycle with 0 bytes allocated per iteration.
        AllocAssert.PerOperation(
            () =>
            {
                using AsyncWriteGuard<int> writeGuard = ConsumeCompleted(rw.WriteAsync());
                ValueTask<AsyncReadGuard<int>> r1 = rw.ReadAsync();
                ValueTask<AsyncReadGuard<int>> r2 = rw.ReadAsync();
                writeGuard.Dispose();

                using AsyncReadGuard<int> rg1 = ConsumeCompleted(r1);
                using AsyncReadGuard<int> rg2 = ConsumeCompleted(r2);
                ValueTask<AsyncWriteGuard<int>> nextWrite = rw.WriteAsync();
                rg1.Dispose();
                rg2.Dispose();

                using AsyncWriteGuard<int> wg = ConsumeCompleted(nextWrite);
                wg.Value++;
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 8);

        using AsyncReadGuard<int> finalRead = ConsumeCompleted(rw.ReadAsync());
        Assert.True(finalRead.Value >= 1001);
    }

    private static T ConsumeCompleted<T>(ValueTask<T> valueTask)
    {
        if (!valueTask.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Expected ValueTask to be completed synchronously before consuming.");
        }

        return valueTask.Result;
    }

    [Fact]
    public async Task AsyncMutex_DoubleAwaitContendedValueTask_ThrowsInvalidOperationException()
    {
        using var mutex = new AsyncMutex<int>(10);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();
        ValueTask<AsyncMutexGuard<int>> contended = mutex.LockAsync();
        holder.Dispose();

        using (AsyncMutexGuard<int> first = await contended)
        {
            Assert.Equal(10, first.Value);
        }

#pragma warning disable FE0507 // Intentionally verifying runtime stale-token rejection on double-await
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await contended);
#pragma warning restore FE0507
    }

    [Fact]
    public async Task AsyncRwLock_DoubleAwaitContendedValueTasks_ThrowsInvalidOperationException()
    {
        using var rw = new AsyncRwLock<int>(20);

        AsyncWriteGuard<int> writer = await rw.WriteAsync();
        ValueTask<AsyncReadGuard<int>> contendedRead = rw.ReadAsync();
        writer.Dispose();

        using (AsyncReadGuard<int> rg = await contendedRead)
        {
            Assert.Equal(20, rg.Value);
        }

#pragma warning disable FE0507 // Intentionally verifying runtime stale-token rejection on double-await
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await contendedRead);
#pragma warning restore FE0507

        AsyncReadGuard<int> reader = await rw.ReadAsync();
        ValueTask<AsyncWriteGuard<int>> contendedWrite = rw.WriteAsync();
        reader.Dispose();

        using (AsyncWriteGuard<int> wg = await contendedWrite)
        {
            wg.Value = 25;
        }

#pragma warning disable FE0507 // Intentionally verifying runtime stale-token rejection on double-await
        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await contendedWrite);
#pragma warning restore FE0507
    }

    [Fact]
    public async Task AsyncMutex_CancelableTokenRecycleAndHighConcurrencyOverflow_StaysCorrect()
    {
        using var mutex = new AsyncMutex<int>(0);
        using var cts = new CancellationTokenSource();

        // Exceed MaxPooledWaiters (32) concurrently to exercise pool cap & drop path.
        const int waiterCount = 48;
        AsyncMutexGuard<int> holder = await mutex.LockAsync();
        var tasks = new Task[waiterCount];
        for (int i = 0; i < waiterCount; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                using AsyncMutexGuard<int> g = await mutex.LockAsync(cts.Token);
                g.Value++;
            });
        }

        // Wait until all 48 tasks have had a chance to enqueue, then release.
        await Task.Yield();
        holder.Dispose();
        await Task.WhenAll(tasks);

        using AsyncMutexGuard<int> check = await mutex.LockAsync();
        Assert.Equal(waiterCount, check.Value);
    }

    [Fact]
    public async Task AsyncRwLock_CancelableTokenRecycleAndHighConcurrencyOverflow_StaysCorrect()
    {
        using var rw = new AsyncRwLock<int>(0);
        using var cts = new CancellationTokenSource();

        const int readerCount = 40;
        const int writerCount = 40;
        AsyncWriteGuard<int> holder = await rw.WriteAsync();

        var tasks = new List<Task>(readerCount + writerCount);
        for (int i = 0; i < writerCount; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using AsyncWriteGuard<int> wg = await rw.WriteAsync(cts.Token);
                wg.Value++;
            }));
        }

        for (int i = 0; i < readerCount; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                using AsyncReadGuard<int> rg = await rw.ReadAsync(cts.Token);
                Assert.True(rg.Value >= 0);
            }));
        }

        await Task.Yield();
        holder.Dispose();
        await Task.WhenAll(tasks);

        using AsyncReadGuard<int> finalRead = await rw.ReadAsync();
        Assert.Equal(writerCount, finalRead.Value);
    }

    [Fact]
    public async Task AsyncMutex_UnawaitedCompletedContendedWaiter_DoesNotCorruptSubsequentLocks()
    {
        using var mutex = new AsyncMutex<int>(0);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();
        ValueTask<AsyncMutexGuard<int>> vt = mutex.LockAsync();
        holder.Dispose();

        // Now consume vt and release it, then do more contended rounds.
        using (AsyncMutexGuard<int> g = await vt)
        {
            g.Value = 7;
        }

        using AsyncMutexGuard<int> verify = await mutex.LockAsync();
        Assert.Equal(7, verify.Value);
    }

    [Fact]
    public async Task AsyncMutex_AndAsyncRwLock_RaceCancellationAgainstGrant_NeverCorruptsRecycledWaiter()
    {
        // Hammer the race between cts.Cancel() and lock Release() across hundreds of rounds
        // so any stale cancellation callback firing against a re-rented pooled waiter would surface immediately.
        using var mutex = new AsyncMutex<int>(0);
        using var rw = new AsyncRwLock<int>(0);

        for (int i = 0; i < 200; i++)
        {
            using var cts = new CancellationTokenSource();
            AsyncMutexGuard<int> mHolder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> mWait = mutex.LockAsync(cts.Token);

            Task tCancel = Task.Run(cts.Cancel);
            Task tRelease = Task.Run(() => mHolder.Dispose());
            await Task.WhenAll(tCancel, tRelease);

            try
            {
                using AsyncMutexGuard<int> mg = await mWait;
                mg.Value++;
            }
            catch (OperationCanceledException)
            {
            }

            // Immediately follow with an uncanceled contended acquisition that reuses the pool.
            AsyncMutexGuard<int> mFollowHolder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> mFollowWait = mutex.LockAsync();
            mFollowHolder.Dispose();
            using (AsyncMutexGuard<int> mg2 = await mFollowWait)
            {
                mg2.Value++;
            }

            using var rwCts = new CancellationTokenSource();
            AsyncWriteGuard<int> wHolder = await rw.WriteAsync();
            ValueTask<AsyncReadGuard<int>> rWait = rw.ReadAsync(rwCts.Token);
            ValueTask<AsyncWriteGuard<int>> wWait = rw.WriteAsync(rwCts.Token);

            Task rCancel = Task.Run(rwCts.Cancel);
            Task rRelease = Task.Run(() => wHolder.Dispose());
            await Task.WhenAll(rCancel, rRelease);

            try
            {
                using AsyncReadGuard<int> rg = await rWait;
                _ = rg.Value;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                using AsyncWriteGuard<int> wg = await wWait;
                wg.Value++;
            }
            catch (OperationCanceledException)
            {
            }

            // Immediately follow with uncanceled contended read+write to exercise recycled waiters.
            AsyncWriteGuard<int> wFollow = await rw.WriteAsync();
            ValueTask<AsyncReadGuard<int>> rFollow = rw.ReadAsync();
            wFollow.Dispose();
            using (AsyncReadGuard<int> rg2 = await rFollow)
            {
                Assert.True(rg2.Value >= 0);
            }
        }
    }

    [Fact]
    public async Task AsyncMutex_ThrowingSyncContextOnRelease_DoesNotThrowOrDeadlock_AndWakesNextWaiter()
    {
        using var mutex = new AsyncMutex<int>(10);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();

        var brokenContext = new ThrowingSynchronizationContext();
        ValueTask<AsyncMutexGuard<int>> brokenWait = mutex.LockAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncMutexGuard<int> g = await brokenWait;
            g.Value += 100;
        });

        ValueTask<AsyncMutexGuard<int>> healthyWait = mutex.LockAsync();

        // Guard disposal must never throw and must reclaim ownership from the broken waiter to wake healthyWait.
        holder.Dispose();

        using (AsyncMutexGuard<int> healthy = await healthyWait.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(10, healthy.Value);
            healthy.Value = 42;
        }

        // Also verify when the broken waiter is the ONLY queued waiter: mutex must unlock cleanly.
        AsyncMutexGuard<int> holder2 = await mutex.LockAsync();
        ValueTask<AsyncMutexGuard<int>> onlyBroken = mutex.LockAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncMutexGuard<int> g = await onlyBroken;
            g.Value += 100;
        });

        holder2.Dispose();

        using AsyncMutexGuard<int> afterUnlock = await mutex.LockAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, afterUnlock.Value);
    }

    [Fact]
    public async Task AsyncMutex_ThrowingTaskSchedulerOnRelease_DoesNotThrowOrDeadlock()
    {
        using var mutex = new AsyncMutex<int>(1);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();

        var brokenScheduler = new ThrowingTaskScheduler();
        ValueTask<AsyncMutexGuard<int>> brokenWait = mutex.LockAsync();
        var waiterAttached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Attach continuation from inside a Task running on a custom TaskScheduler (with null SyncContext).
        Task schedulerStarter = Task.Factory.StartNew(
            () =>
            {
                SynchronizationContext? prev = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try
                {
                    _ = AwaitBrokenAsync();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prev);
                    waiterAttached.TrySetResult();
                }

                async Task AwaitBrokenAsync()
                {
                    using AsyncMutexGuard<int> g = await brokenWait;
                    g.Value += 50;
                }
            },
            CancellationToken.None,
            TaskCreationOptions.None,
            brokenScheduler);

        await waiterAttached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await schedulerStarter.WaitAsync(TimeSpan.FromSeconds(5));
        brokenScheduler.ThrowOnQueue = true;

        ValueTask<AsyncMutexGuard<int>> healthyWait = mutex.LockAsync();
        holder.Dispose();

        using AsyncMutexGuard<int> healthy = await healthyWait.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, healthy.Value);
    }

    [Fact]
    public async Task AsyncMutex_InlineConsumingThenThrowingSyncContext_DoesNotRevokeDeliveredGuard()
    {
        using var mutex = new AsyncMutex<int>(5);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();

        var inlineThenThrow = new ThrowingSynchronizationContext(runInlineBeforeThrow: true);
        var releaseFirstGuard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstAcquired = false;
        int observedFirstValue = -1;

        ValueTask<AsyncMutexGuard<int>> wait1 = mutex.LockAsync();
        Task firstTask = StartAwaitOnContext(inlineThenThrow, async () =>
        {
            using AsyncMutexGuard<int> g1 = await wait1;
            firstAcquired = true;
            observedFirstValue = g1.Value;
            await releaseFirstGuard.Task.ConfigureAwait(false);
            g1.Value = 9;
        });

        ValueTask<AsyncMutexGuard<int>> wait2 = mutex.LockAsync();

        // Release hands off to wait1; Post runs inline (consuming g1) and then throws.
        // Because wait1 consumed the guard, wait2 must NOT be granted yet (mutual exclusion preserved).
        holder.Dispose();

        Assert.True(firstAcquired);
        Assert.Equal(5, observedFirstValue);
        Assert.False(wait2.IsCompleted);

        releaseFirstGuard.SetResult();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

        using AsyncMutexGuard<int> g2 = await wait2.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(9, g2.Value);
    }

    [Fact]
    public async Task AsyncMutex_ThrowingSyncContextOnDispose_FaultsAllRemainingWaiters()
    {
        var mutex = new AsyncMutex<int>(0);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();

        var brokenContext = new ThrowingSynchronizationContext();
        ValueTask<AsyncMutexGuard<int>> brokenWait = mutex.LockAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncMutexGuard<int> g = await brokenWait;
            _ = g.Value;
        });

        ValueTask<AsyncMutexGuard<int>> healthy1 = mutex.LockAsync();
        ValueTask<AsyncMutexGuard<int>> healthy2 = mutex.LockAsync();

        // Dispose must not throw and must fault every remaining queued waiter with ObjectDisposedException.
        mutex.Dispose();

        _ = await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await healthy1.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await healthy2.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        holder.Dispose();
    }

    [Fact]
    public async Task AsyncRwLock_OnWaiterCanceledWithThrowingSyncContext_DrainsUnblockedReadersWithoutDeadlock()
    {
        using var rw = new AsyncRwLock<int>(100);
        AsyncReadGuard<int> r0 = await rw.ReadAsync();

        using var cts = new CancellationTokenSource();
        var brokenContext = new ThrowingSynchronizationContext();
        ValueTask<AsyncWriteGuard<int>> canceledWriter = rw.WriteAsync(cts.Token);
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncWriteGuard<int> wg = await canceledWriter;
            wg.Value++;
        });

        // Healthy readers queued behind the writer.
        ValueTask<AsyncReadGuard<int>> r1 = rw.ReadAsync();
        ValueTask<AsyncReadGuard<int>> r2 = rw.ReadAsync();

        // Canceling the writer throws in brokenContext.Post; R1 and R2 must still be drained and granted.
        cts.Cancel();

        using (AsyncReadGuard<int> rg1 = await r1.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        using (AsyncReadGuard<int> rg2 = await r2.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(100, rg1.Value);
            Assert.Equal(100, rg2.Value);
        }

        r0.Dispose();

        // Verify no leaked reader tokens: a subsequent writer must acquire cleanly.
        using AsyncWriteGuard<int> wAfter = await rw.WriteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        wAfter.Value = 101;
    }

    [Fact]
    public async Task AsyncRwLock_DrainWaitersWithThrowingSyncContext_ReclaimsOrphanedTokensAndNeverDeadlocks()
    {
        using var rw = new AsyncRwLock<int>(7);
        var brokenContext = new ThrowingSynchronizationContext();

        // Case 1: ReleaseWrite wakes [broken R1, healthy R2, healthy R3] with healthy W2 behind them.
        AsyncWriteGuard<int> w0 = await rw.WriteAsync();
        ValueTask<AsyncReadGuard<int>> r1Broken = rw.ReadAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncReadGuard<int> rg = await r1Broken;
            _ = rg.Value;
        });

        ValueTask<AsyncReadGuard<int>> r2Healthy = rw.ReadAsync();
        ValueTask<AsyncReadGuard<int>> r3Healthy = rw.ReadAsync();
        ValueTask<AsyncWriteGuard<int>> w2Healthy = rw.WriteAsync();

        // Guard disposal must not throw and must still grant R2 and R3 while reclaiming R1's orphaned read token.
        w0.Dispose();

        using (AsyncReadGuard<int> rg2 = await r2Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        using (AsyncReadGuard<int> rg3 = await r3Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(7, rg2.Value);
            Assert.Equal(7, rg3.Value);
        }

        // Because R1's orphaned read token was reclaimed, W2 must now acquire once R2 and R3 dispose.
        using (AsyncWriteGuard<int> wg2 = await w2Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            wg2.Value = 8;
        }

        // Case 2: ReleaseWrite wakes ONLY broken readers [R1, R2] with healthy W3 behind them -> W3 wakes immediately.
        AsyncWriteGuard<int> wHold = await rw.WriteAsync();
        ValueTask<AsyncReadGuard<int>> b1 = rw.ReadAsync();
        ValueTask<AsyncReadGuard<int>> b2 = rw.ReadAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncReadGuard<int> rg = await b1;
            _ = rg.Value;
        });
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncReadGuard<int> rg = await b2;
            _ = rg.Value;
        });
        ValueTask<AsyncWriteGuard<int>> w3Healthy = rw.WriteAsync();

        wHold.Dispose();

        using (AsyncWriteGuard<int> wg3 = await w3Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(8, wg3.Value);
            wg3.Value = 9;
        }

        // Case 3: ReleaseRead wakes a broken writer W4 with healthy readers [R4, R5] behind it -> W4 reclaimed, R4 & R5 wake.
        AsyncReadGuard<int> rHold = await rw.ReadAsync();
        ValueTask<AsyncWriteGuard<int>> w4Broken = rw.WriteAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncWriteGuard<int> wg = await w4Broken;
            wg.Value = 999;
        });
        ValueTask<AsyncReadGuard<int>> r4Healthy = rw.ReadAsync();
        ValueTask<AsyncReadGuard<int>> r5Healthy = rw.ReadAsync();

        rHold.Dispose();

        using (AsyncReadGuard<int> rg4 = await r4Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        using (AsyncReadGuard<int> rg5 = await r5Healthy.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(9, rg4.Value);
            Assert.Equal(9, rg5.Value);
        }

        using AsyncWriteGuard<int> finalWrite = await rw.WriteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(9, finalWrite.Value);
    }

    [Fact]
    public async Task AsyncRwLock_ThrowingSyncContextOnDispose_FaultsAllRemainingWaiters()
    {
        var rw = new AsyncRwLock<int>(0);
        AsyncWriteGuard<int> holder = await rw.WriteAsync();

        var brokenContext = new ThrowingSynchronizationContext();
        ValueTask<AsyncReadGuard<int>> brokenRead = rw.ReadAsync();
        _ = StartAwaitOnContext(brokenContext, async () =>
        {
            using AsyncReadGuard<int> rg = await brokenRead;
            _ = rg.Value;
        });

        ValueTask<AsyncReadGuard<int>> healthyRead = rw.ReadAsync();
        ValueTask<AsyncWriteGuard<int>> healthyWrite = rw.WriteAsync();

        rw.Dispose();

        _ = await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await healthyRead.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await healthyWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        holder.Dispose();
    }

    [Fact]
    public async Task PooledWaiters_ConcurrentDoubleAwaitWhilePending_RejectsSecondAndPreservesFirstContext()
    {
        var tenant = new AsyncLocal<string>();

        // 1. AsyncMutex waiter
        using (var mutex = new AsyncMutex<int>(11))
        {
            AsyncMutexGuard<int> holder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> pending = mutex.LockAsync();

            var contextA = new TrackingSynchronizationContext();
            var contextB = new TrackingSynchronizationContext();
            string? observedTenant = null;

            tenant.Value = "tenant-A";
            Task consumer1 = StartAwaitOnContext(contextA, async () =>
            {
                using AsyncMutexGuard<int> g = await pending;
                observedTenant = tenant.Value;
                Assert.Equal(11, g.Value);
            });

            // Consumer 2 attempts to register a continuation on the same pending ValueTask under different
            // ExecutionContext & SyncContext. ValueTaskAwaiter.OnCompleted passes FlowExecutionContext | UseSchedulingContext.
            tenant.Value = "tenant-B";
            Assert.Throws<InvalidOperationException>(() =>
                RunOnContext(contextB, () => pending.GetAwaiter().OnCompleted(static () => { })));

            holder.Dispose();
            await consumer1.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("tenant-A", observedTenant);
            Assert.Equal(1, contextA.PostCount);
            Assert.Equal(0, contextB.PostCount);
        }

        // 2. AsyncRwLock read and write waiters
        using (var rw = new AsyncRwLock<int>(22))
        {
            AsyncWriteGuard<int> wHolder = await rw.WriteAsync();
            ValueTask<AsyncReadGuard<int>> pendingRead = rw.ReadAsync();

            var readCtxA = new TrackingSynchronizationContext();
            var readCtxB = new TrackingSynchronizationContext();
            string? observedReadTenant = null;

            tenant.Value = "read-A";
            Task readConsumer1 = StartAwaitOnContext(readCtxA, async () =>
            {
                using AsyncReadGuard<int> rg = await pendingRead;
                observedReadTenant = tenant.Value;
                Assert.Equal(22, rg.Value);
            });

            tenant.Value = "read-B";
            Assert.Throws<InvalidOperationException>(() =>
                RunOnContext(readCtxB, () => pendingRead.GetAwaiter().OnCompleted(static () => { })));

            wHolder.Dispose();
            await readConsumer1.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("read-A", observedReadTenant);
            Assert.Equal(1, readCtxA.PostCount);
            Assert.Equal(0, readCtxB.PostCount);

            AsyncReadGuard<int> rHolder = await rw.ReadAsync();
            ValueTask<AsyncWriteGuard<int>> pendingWrite = rw.WriteAsync();

            var writeCtxA = new TrackingSynchronizationContext();
            var writeCtxB = new TrackingSynchronizationContext();
            string? observedWriteTenant = null;

            tenant.Value = "write-A";
            Task writeConsumer1 = StartAwaitOnContext(writeCtxA, async () =>
            {
                using AsyncWriteGuard<int> wg = await pendingWrite;
                observedWriteTenant = tenant.Value;
                wg.Value = 33;
            });

            tenant.Value = "write-B";
            Assert.Throws<InvalidOperationException>(() =>
                RunOnContext(writeCtxB, () => pendingWrite.GetAwaiter().OnCompleted(static () => { })));

            rHolder.Dispose();
            await writeConsumer1.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("write-A", observedWriteTenant);
            Assert.Equal(1, writeCtxA.PostCount);
            Assert.Equal(0, writeCtxB.PostCount);
        }
    }

    [Fact]
    public async Task AsyncMutex_OnCompletedThrowsAfterGrant_ReclaimsOrphanedGuardWithoutDeadlock()
    {
        using var mutex = new AsyncMutex<int>(55);
        AsyncMutexGuard<int> holder = await mutex.LockAsync();
        ValueTask<AsyncMutexGuard<int>> contended = mutex.LockAsync();

        // Grant before OnCompleted is invoked, simulating the race between IsCompleted and OnCompleted.
        holder.Dispose();

        var brokenContext = new ThrowingSynchronizationContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(brokenContext);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                contended.GetAwaiter().OnCompleted(static () => { }));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        // The orphaned guard must have been disposed automatically so the mutex is unlocked.
        using AsyncMutexGuard<int> next = await mutex.LockAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(55, next.Value);
    }

    [Fact]
    public async Task PooledWaiters_InlineOnCompleted_DefersPoolReturnUntilOnCompletedExits()
    {
        var inlineContext = new InlineSynchronizationContext();

        // 1. AsyncMutex
        using (var mutex = new AsyncMutex<int>(10))
        {
            AsyncMutexGuard<int> holder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> vt1 = mutex.LockAsync();
            holder.Dispose();

            AsyncMutexGuard<int> g1 = default;
            ValueTask<AsyncMutexGuard<int>> vt2 = default;
            long allocatedWhileInFlight = -1;

            RunOnContext(
                inlineContext,
                () => vt1.GetAwaiter().OnCompleted(() =>
                {
                    g1 = vt1.GetAwaiter().GetResult();

                    // While _core.OnCompleted is still on the call stack, vt1's waiter must NOT
                    // have been reset or returned to the pool, so vt2 must allocate a distinct waiter.
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    vt2 = mutex.LockAsync();
                    allocatedWhileInFlight = GC.GetAllocatedBytesForCurrentThread() - before;
                }));

            Assert.True(allocatedWhileInFlight > 0, "Waiter was returned to pool while OnCompleted was still in flight.");

            // Once OnCompleted exits its finally block, vt1's waiter is reset and returned to the pool,
            // so vt3 reuses it with zero heap allocations.
            long beforeAfterExit = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AsyncMutexGuard<int>> vt3 = mutex.LockAsync();
            long allocatedAfterExit = GC.GetAllocatedBytesForCurrentThread() - beforeAfterExit;
            Assert.Equal(0, allocatedAfterExit);

            Assert.Equal(10, g1.Value);
            g1.Value = 11;
            g1.Dispose();

            using (AsyncMutexGuard<int> g2 = await vt2.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(11, g2.Value);
                g2.Value = 12;
            }

            using (AsyncMutexGuard<int> g3 = await vt3.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(12, g3.Value);
            }
        }

        // 2. AsyncRwLock read waiter
        using (var rw = new AsyncRwLock<int>(20))
        {
            AsyncWriteGuard<int> wHolder = await rw.WriteAsync();
            ValueTask<AsyncReadGuard<int>> r1 = rw.ReadAsync();
            wHolder.Dispose();

            AsyncReadGuard<int> rg1 = default;
            ValueTask<AsyncWriteGuard<int>> blockingWrite = default;
            ValueTask<AsyncReadGuard<int>> r2 = default;
            long allocatedWhileInFlight = -1;

            RunOnContext(
                inlineContext,
                () => r1.GetAwaiter().OnCompleted(() =>
                {
                    rg1 = r1.GetAwaiter().GetResult();
                    blockingWrite = rw.WriteAsync();

                    long before = GC.GetAllocatedBytesForCurrentThread();
                    r2 = rw.ReadAsync();
                    allocatedWhileInFlight = GC.GetAllocatedBytesForCurrentThread() - before;
                }));

            Assert.True(allocatedWhileInFlight > 0, "Read waiter was returned to pool while OnCompleted was still in flight.");

            long beforeAfterExit = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AsyncReadGuard<int>> r3 = rw.ReadAsync();
            long allocatedAfterExit = GC.GetAllocatedBytesForCurrentThread() - beforeAfterExit;
            Assert.Equal(0, allocatedAfterExit);

            Assert.Equal(20, rg1.Value);
            rg1.Dispose();

            using (AsyncWriteGuard<int> wg = await blockingWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                wg.Value = 21;
            }

            using (AsyncReadGuard<int> rg2 = await r2.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            using (AsyncReadGuard<int> rg3 = await r3.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(21, rg2.Value);
                Assert.Equal(21, rg3.Value);
            }
        }

        // 3. AsyncRwLock write waiter
        using (var rw = new AsyncRwLock<int>(30))
        {
            AsyncReadGuard<int> rHolder = await rw.ReadAsync();
            ValueTask<AsyncWriteGuard<int>> w1 = rw.WriteAsync();
            rHolder.Dispose();

            AsyncWriteGuard<int> wg1 = default;
            ValueTask<AsyncWriteGuard<int>> w2 = default;
            long allocatedWhileInFlight = -1;

            RunOnContext(
                inlineContext,
                () => w1.GetAwaiter().OnCompleted(() =>
                {
                    wg1 = w1.GetAwaiter().GetResult();

                    long before = GC.GetAllocatedBytesForCurrentThread();
                    w2 = rw.WriteAsync();
                    allocatedWhileInFlight = GC.GetAllocatedBytesForCurrentThread() - before;
                }));

            Assert.True(allocatedWhileInFlight > 0, "Write waiter was returned to pool while OnCompleted was still in flight.");

            long beforeAfterExit = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AsyncWriteGuard<int>> w3 = rw.WriteAsync();
            long allocatedAfterExit = GC.GetAllocatedBytesForCurrentThread() - beforeAfterExit;
            Assert.Equal(0, allocatedAfterExit);

            wg1.Value = 31;
            wg1.Dispose();

            using (AsyncWriteGuard<int> wg2 = await w2.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(31, wg2.Value);
                wg2.Value = 32;
            }

            using (AsyncWriteGuard<int> wg3 = await w3.AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(32, wg3.Value);
            }
        }
    }

    [Fact]
    public async Task PooledWaiters_InlineConsumingThenThrowingOnCompleted_PreservesGuardAndRetiresWaiter()
    {
        var inlineThenThrow = new ThrowingSynchronizationContext(runInlineBeforeThrow: true);

        // 1. AsyncMutex
        using (var mutex = new AsyncMutex<int>(40))
        {
            AsyncMutexGuard<int> holder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> vt1 = mutex.LockAsync();
            holder.Dispose();

            AsyncMutexGuard<int> g1 = default;
            Assert.Throws<InvalidOperationException>(() =>
                RunOnContext(inlineThenThrow, () => vt1.GetAwaiter().OnCompleted(() => g1 = vt1.GetAwaiter().GetResult())));

            // Guard was consumed before Post threw: it must remain valid and still hold the lock.
            Assert.False(mutex.TryLock(out _));
            Assert.Equal(40, g1.Value);

            // Waiter must have been retired (not returned to the pool), so a contended acquisition allocates.
            long before = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AsyncMutexGuard<int>> vt2 = mutex.LockAsync();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated > 0, "Waiter whose OnCompleted threw must be retired rather than pooled.");

            g1.Value = 41;
            g1.Dispose();

            using AsyncMutexGuard<int> g2 = await vt2.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(41, g2.Value);
        }

        // 2. AsyncRwLock write waiter
        using (var rw = new AsyncRwLock<int>(50))
        {
            AsyncReadGuard<int> rHolder = await rw.ReadAsync();
            ValueTask<AsyncWriteGuard<int>> w1 = rw.WriteAsync();
            rHolder.Dispose();

            AsyncWriteGuard<int> wg1 = default;
            Assert.Throws<InvalidOperationException>(() =>
                RunOnContext(inlineThenThrow, () => w1.GetAwaiter().OnCompleted(() => wg1 = w1.GetAwaiter().GetResult())));

            Assert.Equal(50, wg1.Value);

            long before = GC.GetAllocatedBytesForCurrentThread();
            ValueTask<AsyncWriteGuard<int>> w2 = rw.WriteAsync();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated > 0, "Write waiter whose OnCompleted threw must be retired rather than pooled.");
            Assert.False(w2.IsCompleted);

            wg1.Value = 51;
            wg1.Dispose();

            using AsyncWriteGuard<int> wg2 = await w2.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(51, wg2.Value);
        }
    }

    [Fact]
    public async Task PooledWaiters_ConcurrentOnCompletedAndDoubleAwaitGetResult_NeverCorruptsSubsequentCaller()
    {
        using var mutex = new AsyncMutex<int>(0);
        using var rw = new AsyncRwLock<int>(0);

        for (int i = 0; i < 150; i++)
        {
            // AsyncMutex: race OnCompleted against Release + illegal double-await GetResult,
            // then immediately verify an innocent contended caller never fails or deadlocks.
            AsyncMutexGuard<int> mHolder = await mutex.LockAsync();
            ValueTask<AsyncMutexGuard<int>> mVt = mutex.LockAsync();
            var mContDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task mOnCompleted = Task.Run(() =>
            {
                try
                {
                    mVt.GetAwaiter().OnCompleted(() =>
                    {
                        try
                        {
                            using AsyncMutexGuard<int> g = mVt.GetAwaiter().GetResult();
                            g.Value++;
                        }
                        catch (InvalidOperationException)
                        {
                        }
                        finally
                        {
                            _ = mContDone.TrySetResult();
                        }
                    });
                }
                catch (InvalidOperationException)
                {
                    _ = mContDone.TrySetResult();
                }
            });

            Task mRelease = Task.Run(() => mHolder.Dispose());

            Task mDoubleAwait = Task.Run(() =>
            {
                var spin = new SpinWait();
                while (true)
                {
                    try
                    {
                        if (mVt.IsCompleted)
                        {
                            using AsyncMutexGuard<int> g = mVt.GetAwaiter().GetResult();
                            g.Value++;
                            return;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        return;
                    }

                    spin.SpinOnce();
                }
            });

            await Task.WhenAll(mOnCompleted, mRelease, mDoubleAwait, mContDone.Task).WaitAsync(TimeSpan.FromSeconds(15));

            // Innocent caller must acquire and complete cleanly without InvalidOperationException or deadlock.
            AsyncMutexGuard<int> innocentHolder = await mutex.LockAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            ValueTask<AsyncMutexGuard<int>> innocentWait = mutex.LockAsync();
            Task innocentTask = Task.Run(async () =>
            {
                using AsyncMutexGuard<int> g = await innocentWait;
                g.Value++;
            });
            innocentHolder.Dispose();
            await innocentTask.WaitAsync(TimeSpan.FromSeconds(15));

            // AsyncRwLock: same race for write waiter.
            AsyncReadGuard<int> rHolder = await rw.ReadAsync();
            ValueTask<AsyncWriteGuard<int>> wVt = rw.WriteAsync();
            var wContDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task wOnCompleted = Task.Run(() =>
            {
                try
                {
                    wVt.GetAwaiter().OnCompleted(() =>
                    {
                        try
                        {
                            using AsyncWriteGuard<int> g = wVt.GetAwaiter().GetResult();
                            g.Value++;
                        }
                        catch (InvalidOperationException)
                        {
                        }
                        finally
                        {
                            _ = wContDone.TrySetResult();
                        }
                    });
                }
                catch (InvalidOperationException)
                {
                    _ = wContDone.TrySetResult();
                }
            });

            Task wRelease = Task.Run(() => rHolder.Dispose());

            Task wDoubleAwait = Task.Run(() =>
            {
                var spin = new SpinWait();
                while (true)
                {
                    try
                    {
                        if (wVt.IsCompleted)
                        {
                            using AsyncWriteGuard<int> g = wVt.GetAwaiter().GetResult();
                            g.Value++;
                            return;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        return;
                    }

                    spin.SpinOnce();
                }
            });

            await Task.WhenAll(wOnCompleted, wRelease, wDoubleAwait, wContDone.Task).WaitAsync(TimeSpan.FromSeconds(15));

            AsyncReadGuard<int> innocentReadHolder = await rw.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            ValueTask<AsyncWriteGuard<int>> innocentWriteWait = rw.WriteAsync();
            Task innocentWriteTask = Task.Run(async () =>
            {
                using AsyncWriteGuard<int> g = await innocentWriteWait;
                g.Value++;
            });
            innocentReadHolder.Dispose();
            await innocentWriteTask.WaitAsync(TimeSpan.FromSeconds(15));
        }

        using AsyncMutexGuard<int> mFinal = await mutex.LockAsync();
        Assert.Equal(300, mFinal.Value);

        using AsyncReadGuard<int> rwFinal = await rw.ReadAsync();
        Assert.Equal(300, rwFinal.Value);
    }

    private sealed class InlineSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    private static Task StartAwaitOnContext(SynchronizationContext context, Func<Task> action)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            return action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void RunOnContext(SynchronizationContext context, Action action)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class ThrowingSynchronizationContext(bool runInlineBeforeThrow = false) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (runInlineBeforeThrow)
            {
                d(state);
            }

            throw new InvalidOperationException("SynchronizationContext has shut down.");
        }
    }

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            _ = Interlocked.Increment(ref _postCount);
            _ = ThreadPool.QueueUserWorkItem(static pair => pair.d(pair.state), (d, state), preferLocal: false);
        }
    }

    private sealed class ThrowingTaskScheduler : TaskScheduler
    {
        public bool ThrowOnQueue { get; set; }

        protected override IEnumerable<Task>? GetScheduledTasks() => null;

        protected override void QueueTask(Task task)
        {
            if (ThrowOnQueue)
            {
                throw new InvalidOperationException("TaskScheduler has shut down.");
            }

            _ = ThreadPool.UnsafeQueueUserWorkItem(
                state => ((ThrowingTaskScheduler)state!).TryExecuteTask(task),
                this);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
    }
}
