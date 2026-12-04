using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Ferrous.Testing;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Ferrous.Testing.Tests;

[CollectionDefinition("AllocAssertSerial", DisableParallelization = true)]
public sealed class AllocAssertSerialGroup;

[Collection("AllocAssertSerial")]
public sealed class AllocAssertExtendedTests
{
    [Fact]
    public async Task ZeroAsync_And_AtMostAsync_PassForZeroAllocAndFailForHeapAlloc()
    {
        await AllocAssert.ZeroAsync(static () => Task.CompletedTask, warmupIterations: 2);
        await AllocAssert.ZeroAsync(static () => ValueTask.CompletedTask, warmupIterations: 2);

        await AllocAssert.AtMostAsync(
            static async () =>
            {
                await Task.CompletedTask;
                _ = new byte[32];
            },
            maxBytes: 4096,
            warmupIterations: 2);

        await AllocAssert.AtMostAsync(
            static () =>
            {
                _ = new byte[32];
                return ValueTask.CompletedTask;
            },
            maxBytes: 4096,
            warmupIterations: 2);

        await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.ZeroAsync(static () =>
            {
                _ = new byte[256];
                return Task.CompletedTask;
            }));

        await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.ZeroAsync(static () =>
            {
                _ = new byte[256];
                return ValueTask.CompletedTask;
            }));
    }

    [Fact]
    public async Task PerOperation_And_PerOperationAsync_EnforceBytePerOpBudgets()
    {
        int acc = 0;
        AllocAssert.PerOperation(() => acc += 1, iterations: 1000, maxBytesPerOp: 0.0, warmupIterations: 2);
        Assert.True(acc >= 1000);

        AllocAssert.PerOperation(static () => _ = new byte[32], iterations: 100, maxBytesPerOp: 256.0, warmupIterations: 2);

        FerrousAssertionException syncFail = Assert.Throws<FerrousAssertionException>(() =>
            AllocAssert.PerOperation(static () => _ = new byte[512], iterations: 50, maxBytesPerOp: 16.0, warmupIterations: 1));
        Assert.Contains("bytes/op", syncFail.Message, StringComparison.Ordinal);

        await AllocAssert.PerOperationAsync(static () => Task.CompletedTask, iterations: 200, maxBytesPerOp: 0.0, warmupIterations: 2);
        await AllocAssert.PerOperationAsync(static () => ValueTask.CompletedTask, iterations: 200, maxBytesPerOp: 0.0, warmupIterations: 2);
#if !DEBUG
        // Debug builds emit class-based async state machines for Edit-and-Continue even with PoolingAsyncValueTaskMethodBuilder.
        await AllocAssert.PerOperationAsync(PooledZeroAllocAsync, iterations: 200, maxBytesPerOp: 0.0, warmupIterations: 4);
#endif

        FerrousAssertionException asyncTaskFail = await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.PerOperationAsync(
                static () =>
                {
                    _ = new byte[512];
                    return Task.CompletedTask;
                },
                iterations: 50,
                maxBytesPerOp: 16.0,
                warmupIterations: 1));
        Assert.Contains("bytes/op", asyncTaskFail.Message, StringComparison.Ordinal);

        FerrousAssertionException asyncVtFail = await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.PerOperationAsync(
                static () =>
                {
                    _ = new byte[512];
                    return ValueTask.CompletedTask;
                },
                iterations: 50,
                maxBytesPerOp: 16.0,
                warmupIterations: 1));
        Assert.Contains("bytes/op", asyncVtFail.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoGc_And_NoGcAsync_PassWhenGcDoesNotFireAndFailWhenGcOccurs()
    {
        int x = 0;
        AllocAssert.NoGc(() => x += 1, warmupIterations: 2);
        await AllocAssert.NoGcAsync(() =>
        {
            x += 1;
            return Task.CompletedTask;
        }, warmupIterations: 2);
        await AllocAssert.NoGcAsync(() =>
        {
            x += 1;
            return ValueTask.CompletedTask;
        }, warmupIterations: 2);
        Assert.True(x > 0);

        FerrousAssertionException syncGcFail = Assert.Throws<FerrousAssertionException>(() =>
            AllocAssert.NoGc(static () => GC.Collect(0, GCCollectionMode.Forced, blocking: true), warmupIterations: 0));
        Assert.Contains("Gen0=", syncGcFail.Message, StringComparison.Ordinal);

        FerrousAssertionException asyncTaskGcFail = await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.NoGcAsync(static () =>
            {
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                return Task.CompletedTask;
            }, warmupIterations: 0));
        Assert.Contains("Gen0=", asyncTaskGcFail.Message, StringComparison.Ordinal);

        FerrousAssertionException asyncVtGcFail = await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.NoGcAsync(static () =>
            {
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                return ValueTask.CompletedTask;
            }, warmupIterations: 0));
        Assert.Contains("Gen0=", asyncVtGcFail.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PerOperation_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 0, maxBytesPerOp: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 10, maxBytesPerOp: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 10, maxBytesPerOp: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 10, maxBytesPerOp: double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 10, maxBytesPerOp: double.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AllocAssert.PerOperation(static () => { }, iterations: 10, maxBytesPerOp: 0, warmupIterations: -1));
    }

    [Fact]
    public async Task ZeroAsync_WithZeroWarmupAndSuspendingValueTaskSource_DoesNotChargeAllocAssertBox()
    {
        var source = new ReusableAsyncSource();
        await AllocAssert.ZeroAsync(() => source.StartZeroAllocAsync(), warmupIterations: 0);
    }

    [Fact]
    public async Task ZeroAsync_DetectsCrossThreadAllocationAfterAsyncSuspension()
    {
        await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.ZeroAsync(
                static async () =>
                {
                    await Task.Yield();
                    _ = new byte[512];
                },
                warmupIterations: 0));

        await Assert.ThrowsAsync<FerrousAssertionException>(() =>
            AllocAssert.ZeroAsync(
                static async ValueTask () =>
                {
                    await Task.Yield();
                    _ = new byte[512];
                },
                warmupIterations: 0));
    }

    private sealed class ReusableAsyncSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public ValueTask StartZeroAllocAsync()
        {
            _core.Reset();
            short version = _core.Version;
            // Synchronously schedule completion right inside OnCompleted (0 bytes allocated by test)
            return new ValueTask(this, version);
        }

        public void GetResult(short token) => _ = _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            _core.SetResult(true);
        }
    }

#if !DEBUG
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask PooledZeroAllocAsync()
    {
        await ValueTask.CompletedTask;
    }
#endif
}
