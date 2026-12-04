using System.Collections.Concurrent;
using Xunit;

namespace Ferrous.Concurrency.Tests;

/// <summary>
/// High-contention, cancellation-storm, and lifecycle-race torture tests for
/// <c>Ferrous.Concurrency</c> primitives across both <c>net10.0</c> and
/// <c>net11.0</c> (<c>runtime-async=on</c>).
/// </summary>
public sealed class ConcurrencyChaosTests
{
    private sealed class LedgerPair
    {
        public long Left { get; set; }

        public long Right { get; set; }
    }

    [Fact]
    public async Task AsyncRwLock_HighContention_CancellationStorm_And_WriterFairness()
    {
        using var rw = new AsyncRwLock<LedgerPair>(new LedgerPair { Left = 100_000, Right = 0 });
        int activeReaders = 0;
        int activeWriters = 0;
        int overlapViolations = 0;
        long totalReads = 0;
        long totalWrites = 0;
        long totalCanceled = 0;

        const int readerWorkers = 12;
        const int writerWorkers = 4;
        const int opsPerWorker = 250;

        Task[] readers = Enumerable.Range(0, readerWorkers).Select(id => Task.Run(async () =>
        {
            var rng = new Random(1000 + id);
            for (int i = 0; i < opsPerWorker; i++)
            {
                using var cts = rng.Next(4) == 0
                    ? new CancellationTokenSource(TimeSpan.FromMilliseconds(rng.Next(0, 3)))
                    : new CancellationTokenSource();

                try
                {
                    using AsyncReadGuard<LedgerPair> guard = await rw.ReadAsync(cts.Token);
                    int r = Interlocked.Increment(ref activeReaders);
                    if (Volatile.Read(ref activeWriters) != 0 || r <= 0)
                    {
                        Interlocked.Increment(ref overlapViolations);
                    }

                    Assert.Equal(100_000, guard.Value.Left + guard.Value.Right);
                    if ((i & 3) == 0)
                    {
                        await Task.Yield();
                    }

                    Interlocked.Decrement(ref activeReaders);
                    Interlocked.Increment(ref totalReads);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref totalCanceled);
                }
            }
        })).ToArray();

        Task[] writers = Enumerable.Range(0, writerWorkers).Select(id => Task.Run(async () =>
        {
            var rng = new Random(2000 + id);
            for (int i = 0; i < opsPerWorker; i++)
            {
                using var cts = rng.Next(4) == 0
                    ? new CancellationTokenSource(TimeSpan.FromMilliseconds(rng.Next(0, 3)))
                    : new CancellationTokenSource();

                try
                {
                    using AsyncWriteGuard<LedgerPair> guard = await rw.WriteAsync(cts.Token);
                    int w = Interlocked.Increment(ref activeWriters);
                    if (w != 1 || Volatile.Read(ref activeReaders) != 0)
                    {
                        Interlocked.Increment(ref overlapViolations);
                    }

                    guard.Value.Left--;
                    if ((i & 3) == 0)
                    {
                        await Task.Yield();
                    }

                    guard.Value.Right++;
                    Assert.Equal(100_000, guard.Value.Left + guard.Value.Right);
                    Interlocked.Decrement(ref activeWriters);
                    Interlocked.Increment(ref totalWrites);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref totalCanceled);
                }
            }
        })).ToArray();

        await Task.WhenAll([.. readers, .. writers]).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, overlapViolations);
        Assert.Equal(0, Volatile.Read(ref activeReaders));
        Assert.Equal(0, Volatile.Read(ref activeWriters));
        Assert.True(totalReads > 0);
        Assert.True(totalWrites > 0);

        using AsyncReadGuard<LedgerPair> finalRead = await rw.ReadAsync();
        Assert.Equal(100_000, finalRead.Value.Left + finalRead.Value.Right);
        Assert.Equal(totalWrites, finalRead.Value.Right);
    }

    [Fact]
    public async Task AsyncRwLock_CancelledWriterAtHead_UnblocksQueuedReaders()
    {
        using var rw = new AsyncRwLock<int>(42);

        // Reader 1 holds the lock.
        using AsyncReadGuard<int> r1 = await rw.ReadAsync();

        // Writer queues behind Reader 1.
        using var writerCts = new CancellationTokenSource();
        ValueTask<AsyncWriteGuard<int>> pendingWriter = rw.WriteAsync(writerCts.Token);
        Assert.False(pendingWriter.IsCompleted);

        // Reader 2 queues behind Writer (writer-fairness).
        ValueTask<AsyncReadGuard<int>> pendingReader2 = rw.ReadAsync();
        Assert.False(pendingReader2.IsCompleted);

        // Cancelling the queued writer must immediately unblock Reader 2 without waiting for Reader 1 to release!
        await writerCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = await pendingWriter);

        using AsyncReadGuard<int> r2 = await pendingReader2.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, r2.Value);
    }

    [Fact]
    public async Task AsyncRwLock_DisposeWithPendingWaiters_FaultsWaitersAndIsIdempotent()
    {
        var rw = new AsyncRwLock<int>(1);
        AsyncWriteGuard<int> held = await rw.WriteAsync();

        Task<AsyncReadGuard<int>> waiter1 = rw.ReadAsync().AsTask();
        Task<AsyncWriteGuard<int>> waiter2 = rw.WriteAsync().AsTask();

        // Concurrent Dispose calls must be idempotent and wake all pending waiters with ObjectDisposedException.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(rw.Dispose)));

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await waiter1.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await waiter2.WaitAsync(TimeSpan.FromSeconds(5)));

        held.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await rw.ReadAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await rw.WriteAsync());
    }

    [Fact]
    public async Task AsyncMutex_HighContention_CancellationStorm_And_ConcurrentDispose()
    {
        var mutex = new AsyncMutex<long>(0);
        int active = 0;
        int overlapViolations = 0;
        long increments = 0;

        Task[] workers = Enumerable.Range(0, 24).Select(id => Task.Run(async () =>
        {
            var rng = new Random(3000 + id);
            for (int i = 0; i < 200; i++)
            {
                using var cts = rng.Next(5) == 0
                    ? new CancellationTokenSource(TimeSpan.FromMilliseconds(rng.Next(0, 2)))
                    : new CancellationTokenSource();

                try
                {
                    using AsyncMutexGuard<long> guard = await mutex.LockAsync(cts.Token);
                    if (Interlocked.Increment(ref active) != 1)
                    {
                        Interlocked.Increment(ref overlapViolations);
                    }

                    guard.Value++;
                    if ((i & 7) == 0)
                    {
                        await Task.Yield();
                    }

                    Interlocked.Decrement(ref active);
                    Interlocked.Increment(ref increments);
                }
                catch (OperationCanceledException)
                {
                    // Expected during cancellation storm
                }
            }
        })).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, overlapViolations);
        using (AsyncMutexGuard<long> check = await mutex.LockAsync())
        {
            Assert.Equal(increments, check.Value);
        }

        // Concurrent Dispose must be idempotent and thread-safe
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(mutex.Dispose)));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await mutex.LockAsync());
    }

    [Fact]
    public async Task TaskScope_SynchronousLockInSpawnedWork_DoesNotDeadlockWithCancel()
    {
        var externalLock = new Lock();
        using var enteredExternal = new ManualResetEventSlim(false);
        using var releaseExternal = new ManualResetEventSlim(false);

        await using var scope = new TaskScope();

        // Thread 1 holds externalLock and calls scope.Cancel() while Thread 2 calls scope.Spawn()
        // whose synchronous prelude acquires externalLock. If Spawn held _gate across work(), this would AB/BA deadlock.
        Task holder = Task.Factory.StartNew(
            () =>
            {
                lock (externalLock)
                {
                    enteredExternal.Set();
                    releaseExternal.Wait(TimeSpan.FromSeconds(10));
                    scope.Cancel();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        Assert.True(enteredExternal.Wait(TimeSpan.FromSeconds(10)));

        Task spawner = Task.Factory.StartNew(
            () =>
            {
                _ = scope.Spawn(ct =>
                {
                    lock (externalLock)
                    {
                        return Task.CompletedTask;
                    }
                });
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        await Task.Delay(20);
        releaseExternal.Set();

        await Task.WhenAll(holder, spawner).WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task TaskScope_ConcurrentCancelDisposeAndDynamicSpawn_HasNoRacesOrUnobservedExceptions()
    {
        for (int round = 0; round < 15; round++)
        {
            var scope = new TaskScope();
            int completed = 0;

            for (int i = 0; i < 16; i++)
            {
                _ = scope.Spawn(async ct =>
                {
                    await Task.Yield();
                    if (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            _ = scope.Spawn(async innerCt =>
                            {
                                await Task.Delay(5, innerCt);
                                Interlocked.Increment(ref completed);
                            });
                        }
                        catch (ObjectDisposedException)
                        {
                            // Expected if DisposeAsync finalized concurrently
                        }
                    }
                });
            }

            // Race concurrent Cancel() and DisposeAsync() calls
            Task[] racers =
            [
                Task.Run(scope.Cancel),
                Task.Run(scope.Cancel),
                Task.Run(async () => await scope.DisposeAsync()),
                Task.Run(async () => await scope.DisposeAsync()),
            ];

            await Task.WhenAll(racers).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task TypedChannel_HighThroughput_MpmcBackpressure_PreservesAllMessages()
    {
        const int producers = 8;
        const int consumers = 8;
        const int messagesPerProducer = 5_000;
        long expectedTotal = (long)producers * messagesPerProducer;
        long expectedSum = 0;
        for (int p = 0; p < producers; p++)
        {
            for (int i = 1; i <= messagesPerProducer; i++)
            {
                expectedSum += i;
            }
        }

        (ChannelSender<int> sender, ChannelReceiver<int> receiver) = TypedChannel.CreateBounded<int>(capacity: 16);
        long receivedCount = 0;
        long receivedSum = 0;

        Task[] consumerTasks = Enumerable.Range(0, consumers).Select(_ => Task.Run(async () =>
        {
            await foreach (int item in receiver.ReceiveAllAsync())
            {
                Interlocked.Increment(ref receivedCount);
                Interlocked.Add(ref receivedSum, item);
            }
        })).ToArray();

        Task[] producerTasks = Enumerable.Range(0, producers).Select(_ => Task.Run(async () =>
        {
            for (int i = 1; i <= messagesPerProducer; i++)
            {
                await sender.SendAsync(i);
            }
        })).ToArray();

        await Task.WhenAll(producerTasks).WaitAsync(TimeSpan.FromSeconds(30));
        sender.Complete();
        await Task.WhenAll(consumerTasks).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(expectedTotal, receivedCount);
        Assert.Equal(expectedSum, receivedSum);
    }

    [Fact]
    public async Task OnceLock_ConcurrentFactoryExceptions_RecoverAndInitializeExactlyOnce()
    {
        var cell = new OnceLock<int>();
        int attempts = 0;
        int successes = 0;
        var results = new ConcurrentBag<int>();

        const int workerCount = 16;
        Task[] workers = Enumerable.Range(0, workerCount).Select(_ => Task.Factory.StartNew(
            () =>
            {
                while (true)
                {
                    try
                    {
                        int val = cell.GetOrInit(() =>
                        {
                            int n = Interlocked.Increment(ref attempts);
                            if (n <= 3)
                            {
                                throw new InvalidOperationException($"transient failure #{n}");
                            }

                            Interlocked.Increment(ref successes);
                            return 777;
                        });

                        results.Add(val);
                        return;
                    }
                    catch (InvalidOperationException)
                    {
                        // Retry until initialization succeeds
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, successes);
        Assert.Equal(workerCount, results.Count);
        Assert.All(results, static v => Assert.Equal(777, v));
    }
}
