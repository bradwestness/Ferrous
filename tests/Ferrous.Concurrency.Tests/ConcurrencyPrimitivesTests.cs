using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class ConcurrencyPrimitivesTests
{
    [Fact]
    public void RwLock_ReadWriteAndTryVariants_WorkCleanly()
    {
        using var rw = new RwLock<int>(10);

        using (var read = rw.Read())
        {
            Assert.Equal(10, read.Value);
        }

        Assert.True(rw.TryWrite(out var write));
        try
        {
            write.Value = 42;
            bool otherRead = false;
            bool otherWrite = false;
            var t = new Thread(() =>
            {
                if (rw.TryRead(out var r))
                {
                    r.Dispose();
                    otherRead = true;
                }

                if (rw.TryWrite(out var w))
                {
                    w.Dispose();
                    otherWrite = true;
                }
            });
            t.Start();
            t.Join();
            Assert.False(otherRead);
            Assert.False(otherWrite);
        }
        finally
        {
            write.Dispose();
        }

        Assert.True(rw.TryRead(out var afterWrite));
        using (afterWrite)
        {
            Assert.Equal(42, afterWrite.Value);
        }

        using (var w2 = rw.Write())
        {
            w2.Value = 99;
        }

        using (var r2 = rw.Read())
        {
            Assert.Equal(99, r2.Value);
        }

        rw.Dispose();
        rw.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = rw.Read());
    }

    [Fact]
    public async Task AsyncRwLock_ConcurrentReadersAndExclusiveWriters()
    {
        using var rw = new AsyncRwLock<int>(0);

        using (var write = await rw.WriteAsync())
        {
            write.Value = 7;
        }

        Task<int>[] readers = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                using var read = await rw.ReadAsync();
                await Task.Yield();
                return read.Value;
            }))
            .ToArray();

        int[] results = await Task.WhenAll(readers);
        Assert.All(results, static v => Assert.Equal(7, v));

        rw.Dispose();
        rw.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await rw.WriteAsync());
    }

    [Fact]
    public void OnceLock_AndLazyLock_InitializeAtMostOnce()
    {
        var once = new OnceLock<string>();
        Assert.False(once.IsInitialized);
        Assert.False(once.TryGet(out _));

        Assert.True(once.TrySet("first"));
        Assert.False(once.TrySet("second"));
        Assert.True(once.IsInitialized);
        Assert.True(once.TryGet(out string? val));
        Assert.Equal("first", val);
        Assert.Equal("first", once.GetOrInit(static () => "ignored"));

        int calls = 0;
        var lazy = new LazyLock<int>(() => Interlocked.Increment(ref calls) * 10);
        Assert.False(lazy.IsInitialized);
        Assert.Equal(10, lazy.Value);
        Assert.Equal(10, lazy.Value);
        Assert.True(lazy.IsInitialized);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TypedChannel_BoundedAndUnbounded_SendReceiveAndComplete()
    {
        (ChannelSender<int> tx, ChannelReceiver<int> rx) = TypedChannel.CreateBounded<int>(4);
        Assert.True(tx.TrySend(1));
        await tx.SendAsync(2);
        tx.Complete();

        Assert.True(rx.TryReceive(out int first));
        Assert.Equal(1, first);
        Assert.Equal(2, await rx.ReceiveAsync());

        (ChannelSender<string> utx, ChannelReceiver<string> urx) = TypedChannel.CreateUnbounded<string>();
        await utx.SendAsync("a");
        await utx.SendAsync("b");
        Assert.True(utx.TryComplete());
        Assert.False(utx.TryComplete());

        var items = new List<string>();
        await foreach (string s in urx.ReceiveAllAsync().ConfigureAwait(false))
        {
            items.Add(s);
        }

        Assert.Equal(["a", "b"], items);
    }

    [Fact]
    [SuppressMessage("Ferrous.Ownership", FerrousDiagnostics.GuardStructCopied, Justification = "Intentionally verifying stale copied guard Value rejection.")]
    public async Task Locks_RejectRecursionAndStaleCopiedGuardValueAccess_AndRwLockDisposeRetriesSafely()
    {
        // Mutex<T>: reject recursion & stale copied guard Value
        var mutex = new Mutex<int>(1);
        using (MutexGuard<int> outer = mutex.Lock())
        {
            Assert.Throws<LockRecursionException>(() =>
            {
                using MutexGuard<int> _ = mutex.Lock();
            });
            Assert.False(mutex.TryLock(out _));
        }

        MutexGuard<int> mg = mutex.Lock();
        MutexGuard<int> mgCopy = mg;
        mg.Dispose();
        using (MutexGuard<int> mg2 = mutex.Lock())
        {
            mg2.Value = 5;
            bool staleThrew = false;
            try
            {
                _ = mgCopy.Value;
            }
            catch (ObjectDisposedException)
            {
                staleThrew = true;
            }

            Assert.True(staleThrew);
        }

        // RwLock<T>: TryRead/TryWrite return false on recursion, Dispose retry after SynchronizationLockException, stale copy Value rejected
        var rw = new RwLock<int>(10);
        ReadGuard<int> rg = rw.Read();
        ReadGuard<int> rgCopy = rg;
        Assert.False(rw.TryRead(out _));
        Assert.False(rw.TryWrite(out _));
        Assert.Throws<SynchronizationLockException>(() => rw.Dispose());
        rg.Dispose();

        using (WriteGuard<int> wg = rw.Write())
        {
            Assert.False(rw.TryRead(out _));
            Assert.False(rw.TryWrite(out _));
            bool staleReadThrew = false;
            try
            {
                _ = rgCopy.Value;
            }
            catch (ObjectDisposedException)
            {
                staleReadThrew = true;
            }

            Assert.True(staleReadThrew);
        }

        // Retry Dispose after all guards released must succeed cleanly (no leaked ReaderWriterLockSlim)
        rw.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = rw.Read());

        // AsyncMutex<T> & AsyncRwLock<T> stale copied guard Value throws ObjectDisposedException
        using var asyncMutex = new AsyncMutex<int>(1);
        AsyncMutexGuard<int> amg = await asyncMutex.LockAsync();
        AsyncMutexGuard<int> amgCopy = amg;
        amg.Dispose();
        using (AsyncMutexGuard<int> amg2 = await asyncMutex.LockAsync())
        {
            amg2.Value = 2;
            Assert.Throws<ObjectDisposedException>(() => _ = amgCopy.Value);
        }

        using var asyncRw = new AsyncRwLock<int>(1);
        AsyncWriteGuard<int> awg = await asyncRw.WriteAsync();
        AsyncWriteGuard<int> awgCopy = awg;
        awg.Dispose();
        using (AsyncWriteGuard<int> awg2 = await asyncRw.WriteAsync())
        {
            awg2.Value = 2;
            Assert.Throws<ObjectDisposedException>(() => _ = awgCopy.Value);
        }
    }

    [Fact]
    public void OnceLock_AndLazyLock_RejectReentrantInitialization()
    {
        var once = new OnceLock<int>();
        Assert.Throws<InvalidOperationException>(() =>
            once.GetOrInit(() =>
            {
                _ = once.TrySet(1);
                return 2;
            }));
        Assert.False(once.IsInitialized);

        // Cell remains usable after rejected re-entrant attempt
        Assert.Equal(42, once.GetOrInit(static () => 42));

        LazyLock<int>? lazy = null;
        lazy = new LazyLock<int>(() => lazy!.Value + 1);
        Assert.Throws<InvalidOperationException>(() => _ = lazy.Value);
    }
}
