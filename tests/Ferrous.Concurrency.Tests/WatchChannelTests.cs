using Ferrous.Concurrency;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class WatchChannelTests
{
    [Fact]
    public async Task LatestValueCoalescing_MultipleReceivers_MarkChangedAndClose()
    {
        (WatchSender<int> tx, WatchReceiver<int> rx1) = WatchChannel.Create(10);
        Assert.Equal(10, tx.Current);
        Assert.Equal(0UL, tx.Version);
        Assert.False(tx.IsClosed);
        Assert.False(rx1.HasChanged);
        Assert.False(rx1.IsClosed);
        Assert.Equal(10, rx1.Borrow());

        // Publish multiple updates before rx1 awaits -> coalesced to latest (30)
        tx.Send(20);
        int modified = tx.SendModify(static v => v + 10);
        Assert.Equal(30, modified);
        Assert.Equal(2UL, tx.Version);
        Assert.True(rx1.HasChanged);

        // Clone preserves unseen status; Subscribe starts at current version (seen)
        WatchReceiver<int> rxClone = rx1.Clone();
        WatchReceiver<int> rxSub = tx.Subscribe();
        Assert.True(rxClone.HasChanged);
        Assert.False(rxSub.HasChanged);
        Assert.Equal(30, rxSub.Borrow());

        // Fast-path WaitForChangeAsync returns true immediately and marks seen
        Assert.True(await rx1.WaitForChangeAsync());
        Assert.Equal(30, rx1.Borrow());
        Assert.False(rx1.HasChanged);

        // BorrowAndUpdate marks seen without awaiting
        Assert.Equal(30, rxClone.BorrowAndUpdate());
        Assert.False(rxClone.HasChanged);

        // MarkChanged forces immediate wake; MarkUnchanged clears it
        rxSub.MarkChanged();
        Assert.True(rxSub.HasChanged);
        rxSub.MarkUnchanged();
        Assert.False(rxSub.HasChanged);
        rxSub.MarkChanged();
        Assert.True(await rxSub.WaitForChangeAsync());
        Assert.False(rxSub.HasChanged);

        // Async wait woken by Send
        ValueTask<bool> waitTask = rx1.WaitForChangeAsync();
        Assert.False(waitTask.IsCompleted);
        tx.Send(40);
        Assert.True(await waitTask);
        Assert.Equal(40, rx1.Borrow());

        // Async wait woken with false on Close/Dispose
        ValueTask<bool> closeWait = rx1.WaitForChangeAsync();
        tx.Dispose();
        tx.Dispose(); // idempotent
        Assert.True(tx.IsClosed);
        Assert.True(rx1.IsClosed);
        Assert.False(await closeWait);
        Assert.False(await rx1.WaitForChangeAsync()); // immediate false after close
        Assert.Throws<ObjectDisposedException>(() => tx.Send(50));
        Assert.Throws<ObjectDisposedException>(() => tx.SendModify(static x => x + 1));
    }

    [Fact]
    public async Task Cancellation_PreCanceledAndInFlight_PreservesUnseenState()
    {
        using var cts1 = new CancellationTokenSource();
        await cts1.CancelAsync();

        (WatchSender<int> tx, WatchReceiver<int> rx) = WatchChannel.Create(1);
        using (tx)
        {
            // Pre-canceled token rejects immediately
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                _ = await rx.WaitForChangeAsync(cts1.Token));

            // In-flight cancellation unlinks waiter cleanly
            using var cts2 = new CancellationTokenSource();
            ValueTask<bool> pending = rx.WaitForChangeAsync(cts2.Token);
            Assert.False(pending.IsCompleted);
            await cts2.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = await pending);

            // Subsequent Send is still delivered cleanly to rx
            tx.Send(2);
            Assert.True(rx.HasChanged);
            Assert.True(await rx.WaitForChangeAsync());
            Assert.Equal(2, rx.Borrow());
        }
    }

    [Fact]
    public async Task SteadyStateUncanceledSendAndWait_AllocatesZeroManagedBytes()
    {
        var pool = new ValueTaskSourcePool<bool>(maxCapacity: 8);
        (WatchSender<int> tx, WatchReceiver<int> rx) = WatchChannel.Create(0, pool);
        using (tx)
        {
            // Prime pool with one async wait + send cycle
            ValueTask<bool> warm = rx.WaitForChangeAsync();
            tx.Send(1);
            Assert.True(await warm);

            int val = 2;
            AllocAssert.PerOperation(
                () =>
                {
                    ValueTask<bool> vt = rx.WaitForChangeAsync();
                    tx.Send(val++);
                    if (!vt.GetAwaiter().GetResult())
                    {
                        throw new InvalidOperationException("Unexpected close");
                    }
                },
                iterations: 1000,
                maxBytesPerOp: 0.0,
                warmupIterations: 4);
        }
    }

    [Fact]
    public async Task SendModify_RejectsReentrantMutations_AndMarkChangedWakesPendingWaiter()
    {
        (WatchSender<int> tx, WatchReceiver<int> rx) = WatchChannel.Create(1);
        using (tx)
        {
            Assert.Throws<InvalidOperationException>(() => tx.SendModify(v =>
            {
                tx.Send(v + 1);
                return v + 2;
            }));

            Assert.Throws<InvalidOperationException>(() => tx.SendModify(v =>
            {
                tx.Dispose();
                return v + 1;
            }));

            // Channel remains healthy after rejected re-entrancy
            Assert.False(tx.IsClosed);
            Assert.Equal(1, rx.Borrow());

            // MarkChanged() while WaitForChangeAsync() is pending must wake the waiter immediately with true
            ValueTask<bool> pending = rx.WaitForChangeAsync();
            Assert.False(pending.IsCompleted);
            rx.MarkChanged();
            Assert.True(await pending);
            Assert.False(rx.HasChanged);
        }
    }
}
