using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class MutexTests
{
    [Fact]
    public void Mutex_LockAndMutateValue_IsThreadSafeAndIdempotentDispose()
    {
        var mutex = new Mutex<int>(0);

        using (var guard = mutex.Lock())
        {
            guard.Value = 10;
            Assert.Equal(10, guard.Value);
        }

        Parallel.For(0, 1000, _ =>
        {
            using var guard = mutex.Lock();
            guard.Value++;
        });

        Assert.Equal(1010, mutex.WithLock(static v => v));

        mutex.WithLock(static v => Assert.Equal(1010, v));

        // Double-dispose is safe and Value throws after dispose
        var manual = mutex.Lock();
        manual.Dispose();
        manual.Dispose();

        bool threw = false;
        try
        {
            _ = manual.Value;
        }
        catch (ObjectDisposedException)
        {
            threw = true;
        }

        Assert.True(threw);
    }

    [Fact]
    public void Mutex_TryLock_SucceedsWhenFreeAndFailsWhenContended()
    {
        var mutex = new Mutex<string>("initial");

        Assert.True(mutex.TryLock(out var held));
        try
        {
            Assert.Equal("initial", held.Value);
            held.Value = "updated";

            bool acquiredFromOtherThread = false;
            var thread = new Thread(() =>
            {
                if (mutex.TryLock(out var other))
                {
                    other.Dispose();
                    acquiredFromOtherThread = true;
                }
            });
            thread.Start();
            thread.Join();

            Assert.False(acquiredFromOtherThread);
        }
        finally
        {
            held.Dispose();
        }

        Assert.True(mutex.TryLock(out var afterRelease));
        using (afterRelease)
        {
            Assert.Equal("updated", afterRelease.Value);
        }
    }

    [Fact]
    public async Task AsyncMutex_LockAsync_FastAndSlowPaths_AreThreadSafe()
    {
        using var mutex = new AsyncMutex<int>(0);

        // Uncontended fast path
        using (var guard = await mutex.LockAsync())
        {
            guard.Value = 5;
        }

        // Contended slow path across concurrent tasks
        Task[] tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(async () =>
            {
                using var guard = await mutex.LockAsync();
                int current = guard.Value;
                await Task.Yield();
                guard.Value = current + 1;
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        using (var guard = await mutex.LockAsync())
        {
            Assert.Equal(37, guard.Value);
        }
    }

    [Fact]
    public async Task AsyncMutex_TryLock_AndCancellation_AndDispose()
    {
        using var mutex = new AsyncMutex<int>(1);

        Assert.True(mutex.TryLock(out var held));
        Assert.False(mutex.TryLock(out var second));
        second.Dispose();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var _ = await mutex.LockAsync(cts.Token);
        });

        held.Value = 42;
        held.Dispose();
        held.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = held.Value);

        Assert.True(mutex.TryLock(out var reacquired));
        using (reacquired)
        {
            Assert.Equal(42, reacquired.Value);
        }

        mutex.Dispose();
        mutex.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await mutex.LockAsync());
        Assert.Throws<ObjectDisposedException>(() => _ = mutex.TryLock(out _));
    }
}
