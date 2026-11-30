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
        utx.Complete();

        var items = new List<string>();
        await foreach (string s in urx.ReceiveAllAsync())
        {
            items.Add(s);
        }

        Assert.Equal(["a", "b"], items);
    }
}
