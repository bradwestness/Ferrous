using System.Collections.Concurrent;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class TaskScopeTests
{
    [Fact]
    public async Task TaskScope_RunAsync_AwaitsAllChildrenIncludingDynamicallySpawned()
    {
        var completed = new ConcurrentBag<int>();

        await TaskScope.RunAsync(async scope =>
        {
            for (int i = 0; i < 4; i++)
            {
                int id = i;
                _ = scope.Spawn(async ct =>
                {
                    await Task.Delay(10, ct);
                    completed.Add(id);

                    // Dynamically spawn a grandchild on the same scope
                    _ = scope.Spawn(async innerCt =>
                    {
                        await Task.Delay(5, innerCt);
                        completed.Add(id + 100);
                    });
                });
            }

            await Task.CompletedTask;
        });

        Assert.Equal(8, completed.Count);
        Assert.Contains(0, completed);
        Assert.Contains(103, completed);
    }

    [Fact]
    public async Task TaskScope_FailFast_CancelsSiblingsAndDrainsBeforePropagating()
    {
        bool siblingCleanedUp = false;
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await TaskScope.RunAsync(async scope =>
            {
                _ = scope.Spawn(async ct =>
                {
                    siblingStarted.SetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    finally
                    {
                        siblingCleanedUp = true;
                    }
                });

                await siblingStarted.Task;

                _ = scope.Spawn(async _ =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("child-fault");
                });
            });
        });

        Assert.Equal("child-fault", ex.Message);
        Assert.True(siblingCleanedUp);
    }

    [Fact]
    public async Task TaskScope_SpawnWithResult_ReturnsValuesAndRespectsParentCancellation()
    {
        await using (var scope = new TaskScope())
        {
            Task<int> a = scope.Spawn(async ct =>
            {
                await Task.Delay(5, ct);
                return 20;
            });
            Task<int> b = scope.Spawn(async ct =>
            {
                await Task.Delay(5, ct);
                return 22;
            });

            await scope.WaitAllAsync();
            Assert.Equal(42, await a + await b);
        }

        // Parent cancellation propagates to scope children
        using var parentCts = new CancellationTokenSource();
        bool childObservedCancel = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var scope = new TaskScope(parentCts.Token))
        {
            _ = scope.Spawn(async ct =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    childObservedCancel = true;
                }
            });

            await started.Task;
            await parentCts.CancelAsync();
            await scope.WaitAllAsync();
        }

        Assert.True(childObservedCancel);
    }

    [Fact]
    public async Task TaskScope_EarlyExitAndDispose_CancelsChildrenAndRejectsPostDisposeSpawn()
    {
        bool drained = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await TaskScope.RunAsync(async scope =>
            {
                _ = scope.Spawn(async ct =>
                {
                    started.SetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    finally
                    {
                        drained = true;
                    }
                });

                await started.Task;
                throw new InvalidOperationException("body-failed");
            });
        });

        Assert.True(drained);

        // DisposeAsync without WaitAllAsync cancels & drains, double-dispose is idempotent, Spawn after dispose throws
        var manual = new TaskScope();
        await manual.DisposeAsync();
        await manual.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = manual.Spawn(static _ => Task.CompletedTask);
        });
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = manual.Spawn(static _ => Task.FromResult(1));
        });
    }

    [Fact]
    public async Task TaskScope_RunAsync_PreservesRootCauseWhenBodyHonorsScopeToken()
    {
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await TaskScope.RunAsync(async scope =>
            {
                _ = scope.Spawn(async ct =>
                {
                    await Task.Delay(5, ct);
                    throw new InvalidOperationException("root-cause-child");
                });

                await Task.Delay(10_000, scope.Token);
            });
        });

        Assert.Equal("root-cause-child", ex.Message);
    }

    [Fact]
    public async Task TaskScope_NonGenericSpawnTransitionsToCanceled_AndDisposeDrainsDespiteThrowingCallback()
    {
        bool childDrained = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new TaskScope();

        Task child = scope.Spawn(async ct =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                childDrained = true;
            }
        });

        await started.Task;
        using CancellationTokenRegistration reg = scope.Token.Register(static () => throw new InvalidOperationException("cancel-callback-boom"));

        await Assert.ThrowsAsync<AggregateException>(async () => await scope.DisposeAsync());
        Assert.True(childDrained);
        Assert.Equal(TaskStatus.Canceled, child.Status);
    }

    [Fact]
    public async Task TaskScope_RejectsSpawnAndWaitAllOnceDisposeStarts()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new TaskScope();

        _ = scope.Spawn(async _ =>
        {
            started.SetResult();
            await release.Task;
        });

        await started.Task;
        ValueTask disposeTask = scope.DisposeAsync();

        // Dispose has started (draining child): Spawn & WaitAllAsync must reject immediately
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = scope.Spawn(static _ => Task.CompletedTask);
        });
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await scope.WaitAllAsync());

        release.SetResult();
        await disposeTask;
    }
}
