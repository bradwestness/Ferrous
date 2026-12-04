using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks.Sources;
using Ferrous.Concurrency;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class PooledValueTaskSourceTests
{
    [Fact]
    public async Task GenericSource_SyncAndAsyncCompletion_ExceptionsCancelAndReuse()
    {
        var pool = new ValueTaskSourcePool<int>(maxCapacity: 2);
        Assert.Equal(2, pool.MaxCapacity);
        Assert.Equal(0, pool.PooledCount);

        // Synchronous completion before await
        PooledValueTaskSource<int> s1 = pool.Rent();
        short t1 = s1.Token;
        ValueTask<int> vt1 = s1.AsValueTask();
        Assert.True(s1.TrySetResult(t1, 42));
        Assert.False(s1.TrySetResult(t1, 99)); // already completed
        Assert.Throws<InvalidOperationException>(() => s1.SetResult(t1, 100));
        Assert.Equal(42, await vt1);
        Assert.Equal(1, pool.PooledCount);

        // Re-rent reuses same instance with bumped token; stale t1 must fail!
        PooledValueTaskSource<int> s2 = pool.Rent(runContinuationsAsynchronously: false);
        Assert.Same(s1, s2);
        short t2 = s2.Token;
        Assert.NotEqual(t1, t2);
        Assert.False(s2.TrySetResult(t1, 123)); // stale token rejected!
        Assert.False(s2.TrySetException(t1, new InvalidOperationException("stale")));
        Assert.False(s2.TrySetCanceled(t1));

        // Async completion after await starts
        ValueTask<int> vt2 = s2.AsValueTask(t2);
        Task<int> consumer = Task.Run(async () => await vt2);
        s2.SetResult(t2, 77);
        Assert.Equal(77, await consumer);
        Assert.Equal(1, pool.PooledCount);

        // Fault path recycles source cleanly
        PooledValueTaskSource<int> s3 = pool.Rent();
        short t3 = s3.Token;
        ValueTask<int> vt3 = s3.AsValueTask();
        s3.SetException(t3, new InvalidOperationException("boom"));
        Assert.Throws<InvalidOperationException>(() => s3.SetException(t3, new InvalidOperationException("again")));
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await vt3);
        Assert.Equal("boom", ex.Message);
        Assert.Equal(1, pool.PooledCount);

        // Cancellation path recycles source cleanly
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        PooledValueTaskSource<int> s4 = pool.Rent();
        short t4 = s4.Token;
        ValueTask<int> vt4 = s4.AsValueTask();
        s4.SetCanceled(t4, cts.Token);
        Assert.Throws<InvalidOperationException>(() => s4.SetCanceled(t4, cts.Token));
        OperationCanceledException oce = await Assert.ThrowsAsync<OperationCanceledException>(async () => await vt4);
        Assert.Equal(cts.Token, oce.CancellationToken);
        Assert.Equal(1, pool.PooledCount);

        // Pooled source rejects reading Token
        Assert.Throws<InvalidOperationException>(() => _ = s4.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await s4.AsValueTask());

        // Clear empties pool
        pool.Clear();
        Assert.Equal(0, pool.PooledCount);
    }

    [Fact]
    public async Task NonGenericSource_SyncAsyncFaultCancelAndPoolCap()
    {
        var pool = new ValueTaskSourcePool(maxCapacity: 1);
        Assert.Equal(1, pool.MaxCapacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ValueTaskSourcePool(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ValueTaskSourcePool<int>(-1));

        PooledValueTaskSource a = pool.Rent();
        PooledValueTaskSource b = pool.Rent();
        short ta = a.Token;
        short tb = b.Token;

        ValueTask vta = a.AsValueTask();
        ValueTask vtb = b.AsValueTask(tb);
        a.SetResult(ta);
        b.SetResult(tb);

        await vta;
        await vtb;
        // MaxCapacity is 1, so only 1 is retained
        Assert.Equal(1, pool.PooledCount);

        // Exception & cancellation paths
        PooledValueTaskSource c = pool.Rent(runContinuationsAsynchronously: false);
        short tc = c.Token;
        ValueTask vtc = c.AsValueTask();
        c.SetException(tc, new InvalidOperationException("err"));
        Assert.Throws<InvalidOperationException>(() => c.SetResult(tc));
        Assert.Throws<InvalidOperationException>(() => c.SetException(tc, new InvalidOperationException("err2")));
        Assert.Throws<InvalidOperationException>(() => c.SetCanceled(tc));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await vtc);
        Assert.Equal(1, pool.PooledCount);

        PooledValueTaskSource d = pool.Rent();
        short td = d.Token;
        ValueTask vtd = d.AsValueTask();
        d.SetCanceled(td);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await vtd);
        Assert.Equal(1, pool.PooledCount);

        Assert.Throws<InvalidOperationException>(() => _ = d.Token);
        pool.Clear();
        Assert.Equal(0, pool.PooledCount);

        // Shared static convenience helpers
        PooledValueTaskSource sharedVoid = PooledValueTaskSource.Rent();
        short svt = sharedVoid.Token;
        ValueTask sv = sharedVoid.AsValueTask();
        sharedVoid.SetResult(svt);
        await sv;

        PooledValueTaskSource<string> sharedTyped1 = PooledValueTaskSource.Rent<string>();
        short st1 = sharedTyped1.Token;
        ValueTask<string> sv1 = sharedTyped1.AsValueTask();
        sharedTyped1.SetResult(st1, "ok");
        Assert.Equal("ok", await sv1);

        PooledValueTaskSource<string> sharedTyped2 = PooledValueTaskSource<string>.Rent();
        short st2 = sharedTyped2.Token;
        ValueTask<string> sv2 = sharedTyped2.AsValueTask();
        sharedTyped2.SetResult(st2, "ok2");
        Assert.Equal("ok2", await sv2);
    }

    [Fact]
    [SuppressMessage("Ferrous.Concurrency", FerrousDiagnostics.ValueTaskSafetyViolation, Justification = "Intentionally testing runtime rejection of double-await on a PooledValueTaskSource.")]
    public async Task DoubleAwait_ThrowsInvalidOperationException_WithoutDoublePooling()
    {
        var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
        PooledValueTaskSource<int> source = pool.Rent();
        short token = source.Token;
        ValueTask<int> vt = source.AsValueTask();
        source.SetResult(token, 11);

        Assert.Equal(11, await vt);
        Assert.Equal(1, pool.PooledCount);

        // Second await must throw and must NOT push the source into the pool a second time
        await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await vt);
        Assert.Equal(1, pool.PooledCount);

        // Same for non-generic
        var voidPool = new ValueTaskSourcePool(maxCapacity: 4);
        PooledValueTaskSource vSource = voidPool.Rent();
        short vToken = vSource.Token;
        ValueTask vTask = vSource.AsValueTask();
        vSource.SetResult(vToken);

        await vTask;
        Assert.Equal(1, voidPool.PooledCount);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await vTask);
        Assert.Equal(1, voidPool.PooledCount);
    }

    [Fact]
    public async Task SteadyStateRentCompleteAwait_AllocatesZeroManagedBytes()
    {
        var pool = new ValueTaskSourcePool<int>(maxCapacity: 8);
        var voidPool = new ValueTaskSourcePool(maxCapacity: 8);

        // Prime pool with one instance
        PooledValueTaskSource<int> warm = pool.Rent();
        short wt = warm.Token;
        ValueTask<int> wvt = warm.AsValueTask();
        warm.SetResult(wt, 1);
        Assert.Equal(1, await wvt);

        PooledValueTaskSource warmVoid = voidPool.Rent();
        short wvtToken = warmVoid.Token;
        ValueTask wv = warmVoid.AsValueTask();
        warmVoid.SetResult(wvtToken);
        await wv;

        // Per-operation check on the current thread for sync-completed pooled ValueTask cycles
        AllocAssert.PerOperation(
            () =>
            {
                PooledValueTaskSource<int> s = pool.Rent();
                short t = s.Token;
                ValueTask<int> vt = s.AsValueTask();
                s.SetResult(t, 42);
                int r = vt.GetAwaiter().GetResult();
                if (r != 42)
                {
                    throw new InvalidOperationException("Unexpected result");
                }
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 4);

        AllocAssert.PerOperation(
            () =>
            {
                PooledValueTaskSource s = voidPool.Rent();
                short t = s.Token;
                ValueTask vt = s.AsValueTask();
                s.SetResult(t);
                vt.GetAwaiter().GetResult();
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 4);
    }

    [Fact]
    public void ThrowingSyncContinuation_DoesNotWedgeSource_AndBlocksDoubleAwaitDuringCompleting()
    {
        var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
        PooledValueTaskSource<int> source = pool.Rent(runContinuationsAsynchronously: false);
        short token = source.Token;

        bool doubleGetThrew = false;
        ((IValueTaskSource<int>)source).OnCompleted(
            _ =>
            {
                Assert.Equal(99, ((IValueTaskSource<int>)source).GetResult(token));
                try
                {
                    _ = ((IValueTaskSource<int>)source).GetResult(token);
                }
                catch (InvalidOperationException)
                {
                    doubleGetThrew = true;
                }

                throw new InvalidOperationException("Boom in sync continuation");
            },
            state: null,
            token,
            ValueTaskSourceOnCompletedFlags.None);

        Assert.Throws<InvalidOperationException>(() => source.SetResult(token, 99));
        Assert.True(doubleGetThrew);
        // Source MUST have returned to the pool despite the throwing continuation!
        Assert.Equal(1, pool.PooledCount);

        // Same for non-generic PooledValueTaskSource
        var voidPool = new ValueTaskSourcePool(maxCapacity: 4);
        PooledValueTaskSource voidSource = voidPool.Rent(runContinuationsAsynchronously: false);
        short vToken = voidSource.Token;

        ((IValueTaskSource)voidSource).OnCompleted(
            _ =>
            {
                ((IValueTaskSource)voidSource).GetResult(vToken);
                throw new InvalidOperationException("Boom in void continuation");
            },
            state: null,
            vToken,
            ValueTaskSourceOnCompletedFlags.None);

        Assert.Throws<InvalidOperationException>(() => voidSource.SetResult(vToken));
        Assert.Equal(1, voidPool.PooledCount);
    }

    [Fact]
    public async Task PrematureGetResultWhilePending_DoesNotCorruptSubsequentAwait()
    {
        var pool = new ValueTaskSourcePool<int>(maxCapacity: 4);
        PooledValueTaskSource<int> source = pool.Rent();
        short token = source.Token;
        ValueTask<int> vt = source.AsValueTask();

        // Premature GetResult while still pending must throw without marking _consumed = true
        Assert.Throws<InvalidOperationException>(() => _ = ((IValueTaskSource<int>)source).GetResult(token));

        source.SetResult(token, 123);
        Assert.Equal(123, await vt);
        Assert.Equal(1, pool.PooledCount);
    }
}
