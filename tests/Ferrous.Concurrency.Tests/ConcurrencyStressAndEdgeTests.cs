using System.Collections.Concurrent;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrencyStressAndEdgeTests
{
    private sealed class PairState
    {
        public int A { get; set; }

        public int B { get; set; }
    }

    [Fact]
    public void Mutex_ExceptionInWithLock_ReleasesLockAndPreservesCompositeInvariants()
    {
        var mutex = new Mutex<PairState>(new PairState { A = 1000, B = 0 });

        Assert.Throws<InvalidOperationException>(() =>
            mutex.WithLock(static _ => throw new InvalidOperationException("boom")));

        Assert.Throws<InvalidOperationException>(() =>
            mutex.WithLock<int>(static _ => throw new InvalidOperationException("boom2")));

        // Lock must have been released on both exceptions; verify invariant under contention
        Parallel.For(0, 16, _ =>
        {
            for (int i = 0; i < 200; i++)
            {
                using var guard = mutex.Lock();
                guard.Value.A--;
                Thread.Yield();
                guard.Value.B++;
                Assert.Equal(1000, guard.Value.A + guard.Value.B);
            }
        });

        Assert.Equal(1000, mutex.WithLock(static s => s.A + s.B));
    }

    [Fact]
    public async Task AsyncMutex_MidWaitCancellationAndException_DoNotLeakPermitsOrDeadlock()
    {
        using var mutex = new AsyncMutex<int>(0);
        using var cts = new CancellationTokenSource();

        // Hold the lock so the next waiter enters the async slow path
        var held = await mutex.LockAsync();
        try
        {
            Task waiter = Task.Run(async () =>
            {
                using var g = await mutex.LockAsync(cts.Token);
                g.Value = 999;
            });

            // Wait briefly so waiter is queued on SemaphoreSlim.WaitAsync, then cancel mid-wait
            await Task.Delay(30);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiter);
        }
        finally
        {
            held.Dispose();
        }

        // Subsequent acquisition must succeed and value must be untouched
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var g = await mutex.LockAsync();
            g.Value = 7;
            await Task.Yield();
            throw new InvalidOperationException("fail inside critical section");
        });

        using (var finalGuard = await mutex.LockAsync())
        {
            Assert.Equal(7, finalGuard.Value);
        }
    }

    [Fact]
    public async Task RwLock_MultipleReadersOverlap_WritersAreExclusive_AndNoRecursionIsEnforced()
    {
        using var rw = new RwLock<PairState>(new PairState { A = 0, B = 0 });

        // Prove 4 readers genuinely run concurrently (would deadlock if readers were serialized)
        using var barrier = new CountdownEvent(4);
        Task[] concurrentReaders = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() =>
            {
                using var read = rw.Read();
                barrier.Signal();
                Assert.True(barrier.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(read.Value.A, read.Value.B);
            }))
            .ToArray();
        await Task.WhenAll(concurrentReaders);

        // Lock recursion (upgrading read -> write on same thread) throws LockRecursionException without corrupting lock
        using (var read = rw.Read())
        {
            Assert.Throws<LockRecursionException>(() => _ = rw.Write());
            Assert.Equal(0, read.Value.A);
        }

        // High-contention mixed readers & writers verifying composite invariant A == B
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Task[] mixed =
        [
            .. Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    using var r = rw.Read();
                    Assert.Equal(r.Value.A, r.Value.B);
                }
            })),
            .. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    using var w = rw.Write();
                    w.Value.A++;
                    Thread.Yield();
                    w.Value.B++;
                }
            })),
        ];
        await Task.WhenAll(mixed);

        // Guard double-dispose and disposed .Value checks
        var rg = rw.Read();
        rg.Dispose();
        rg.Dispose();
        bool readThrew = false;
        try
        {
            _ = rg.Value;
        }
        catch (ObjectDisposedException)
        {
            readThrew = true;
        }

        Assert.True(readThrew);

        var wg = rw.Write();
        wg.Dispose();
        wg.Dispose();
        bool writeThrew = false;
        try
        {
            _ = wg.Value;
        }
        catch (ObjectDisposedException)
        {
            writeThrew = true;
        }

        Assert.True(writeThrew);

        rw.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = rw.TryRead(out _));
        Assert.Throws<ObjectDisposedException>(() => _ = rw.TryWrite(out _));
        Assert.Throws<ObjectDisposedException>(() => _ = rw.Write());
    }

    [Fact]
    public async Task AsyncRwLock_ConcurrentReaders_WriterOrdering_MidWaitCancellation_AndInvariants()
    {
        using var rw = new AsyncRwLock<PairState>(new PairState { A = 0, B = 0 });

        // 1. Prove multiple async readers genuinely overlap
        var reader1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task r1 = Task.Run(async () =>
        {
            using var g = await rw.ReadAsync();
            reader1Entered.SetResult();
            await releaseReaders.Task;
        });
        Task r2 = Task.Run(async () =>
        {
            using var g = await rw.ReadAsync();
            reader2Entered.SetResult();
            await releaseReaders.Task;
        });

        await Task.WhenAll(reader1Entered.Task, reader2Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Writer must wait until both readers release; also test mid-wait WriteAsync cancellation
        using var writeCts = new CancellationTokenSource();
        Task cancelledWriter = Task.Run(async () =>
        {
            using var g = await rw.WriteAsync(writeCts.Token);
        });
        await Task.Delay(30);
        await writeCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledWriter);

        // Release both readers so a real writer can acquire
        releaseReaders.SetResult();
        await Task.WhenAll(r1, r2);

        // 3. Mid-wait ReadAsync cancellation while blocked behind an active writer
        var activeWriter = await rw.WriteAsync();
        try
        {
            using var readCts = new CancellationTokenSource();
            Task cancelledReader = Task.Run(async () =>
            {
                using var g = await rw.ReadAsync(readCts.Token);
            });
            await Task.Delay(30);
            await readCts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelledReader);
        }
        finally
        {
            activeWriter.Dispose();
        }

        // 4. High-contention async readers + writers checking A == B across awaits (exercises net11 runtime-async)
        Task[] stress =
        [
            .. Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < 40; i++)
                {
                    using var r = await rw.ReadAsync();
                    int a = r.Value.A;
                    await Task.Yield();
                    Assert.Equal(a, r.Value.B);
                }
            })),
            .. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    using var w = await rw.WriteAsync();
                    w.Value.A++;
                    await Task.Yield();
                    w.Value.B++;
                }
            })),
        ];
        await Task.WhenAll(stress);

        using (var finalRead = await rw.ReadAsync())
        {
            Assert.Equal(80, finalRead.Value.A);
            Assert.Equal(80, finalRead.Value.B);
        }

        // 5. Double-dispose & disposed .Value checks
        var rg = await rw.ReadAsync();
        rg.Dispose();
        rg.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = rg.Value);

        var wg = await rw.WriteAsync();
        wg.Dispose();
        wg.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = wg.Value);
    }

    [Fact]
    public async Task OnceLock_AndLazyLock_ThunderingHerdAndExceptionRecovery()
    {
        // Thundering herd on TrySet: exactly 1 of 16 threads wins
        // Use LongRunning dedicated threads so Barrier.SignalAndWait never starves the process ThreadPool on 2-core CI runners.
        const int workers = 16;
        var onceSet = new OnceLock<int>();
        using var startSet = new Barrier(workers);
        int winners = 0;
        Task[] setTasks = Enumerable.Range(1, workers)
            .Select(id => Task.Factory.StartNew(
                () =>
                {
                    startSet.SignalAndWait();
                    if (onceSet.TrySet(id))
                    {
                        Interlocked.Increment(ref winners);
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();
        await Task.WhenAll(setTasks);
        Assert.Equal(1, winners);
        Assert.True(onceSet.TryGet(out int winningId));
        Assert.InRange(winningId, 1, workers);

        // Thundering herd on LazyLock: factory runs strictly once, every thread sees same reference
        int factoryCalls = 0;
        var lazy = new LazyLock<object>(() =>
        {
            Interlocked.Increment(ref factoryCalls);
            Thread.Sleep(15);
            return new object();
        });
        using var startLazy = new Barrier(workers);
        var seen = new ConcurrentBag<object>();
        Task[] lazyTasks = Enumerable.Range(0, workers)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    startLazy.SignalAndWait();
                    seen.Add(lazy.Value);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default))
            .ToArray();
        await Task.WhenAll(lazyTasks);
        Assert.Equal(1, factoryCalls);
        object expected = lazy.Value;
        Assert.All(seen, item => Assert.Same(expected, item));

        // Exception during GetOrInit leaves cell uninitialized so a retry succeeds
        var recoverable = new OnceLock<string>();
        Assert.Throws<InvalidOperationException>(() =>
            recoverable.GetOrInit(static () => throw new InvalidOperationException("transient")));
        Assert.False(recoverable.IsInitialized);
        Assert.Equal("recovered", recoverable.GetOrInit(static () => "recovered"));
        Assert.True(recoverable.IsInitialized);
    }

    [Fact]
    public async Task TypedChannel_Backpressure_Cancellation_ErrorPropagation_AndMultiProducerConsumer()
    {
        // 1. Bounded backpressure & cancellation
        (ChannelSender<int> tx, ChannelReceiver<int> rx) = TypedChannel.CreateBounded<int>(1);
        Assert.True(tx.TrySend(10));
        Assert.False(tx.TrySend(20)); // full

        using var sendCts = new CancellationTokenSource();
        Task blockedSend = tx.SendAsync(20, sendCts.Token).AsTask();
        await Task.Delay(25);
        Assert.False(blockedSend.IsCompleted);
        await sendCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blockedSend);

        Assert.Equal(10, await rx.ReceiveAsync());

        // Mid-wait cancellation on ReceiveAsync
        using var recvCts = new CancellationTokenSource();
        Task blockedRecv = rx.ReceiveAsync(recvCts.Token).AsTask();
        await Task.Delay(25);
        await recvCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blockedRecv);

        // Error propagation via Complete(ex)
        tx.Complete(new InvalidOperationException("channel-fault"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (int _ in rx.ReceiveAllAsync())
            {
            }
        });

        // 2. Multi-producer / multi-consumer stress test (4 producers x 250 = 1000 unique items)
        (ChannelSender<int> mTx, ChannelReceiver<int> mRx) = TypedChannel.CreateBounded<int>(16);
        Task[] producers = Enumerable.Range(0, 4)
            .Select(p => Task.Run(async () =>
            {
                for (int i = 0; i < 250; i++)
                {
                    await mTx.SendAsync((p * 250) + i);
                }
            }))
            .ToArray();

        var received = new ConcurrentBag<int>();
        Task[] consumers = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(async () =>
            {
                await foreach (int item in mRx.ReceiveAllAsync())
                {
                    received.Add(item);
                }
            }))
            .ToArray();

        await Task.WhenAll(producers);
        mTx.Complete();
        await Task.WhenAll(consumers);

        Assert.Equal(1000, received.Count);
        Assert.Equal(1000, received.Distinct().Count());
    }

    [Fact]
    public void TypedChannel_SendAfterComplete_IsRejectedAtCompileTimeWithFE0200_AndSafeStaticsPassFE0501()
    {
        const string badSendAfterComplete = """
            using Ferrous.Concurrency;
            public static class Demo
            {
                public static void Run()
                {
                    var (tx, _) = TypedChannel.CreateUnbounded<int>();
                    tx.Complete();
                    _ = tx.TrySend(1);
                }
            }
            """;

        CompileAssert.Fails(badSendAfterComplete, FerrousDiagnostics.UseAfterMove);

        const string safeStatics = """
            using Ferrous.Concurrency;
            public static class SafeGlobals
            {
                public static readonly Mutex<int> M = new(0);
                public static readonly AsyncMutex<int> AM = new(0);
                public static readonly RwLock<int> RW = new(0);
                public static readonly AsyncRwLock<int> ARW = new(0);
                public static readonly OnceLock<string> Once = new();
                public static readonly LazyLock<int> Lazy = new(static () => 42);
            }
            """;

        CompileResult result = CompileAssert.Succeeds(safeStatics);
        Assert.DoesNotContain(result.Diagnostics, static d => d.Id == FerrousDiagnostics.MutableStaticState);
    }
}
