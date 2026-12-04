using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// A structured concurrency nursery inspired by Rust's <c>std::thread::scope</c> and
/// <c>tokio::task::JoinSet</c>. Guarantees that every child task spawned inside the scope
/// either completes or is cooperatively cancelled and awaited before leaving the
/// <c>await using</c> block—preventing orphaned background tasks and unobserved exceptions.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
[MustUse("Hold the TaskScope in an 'await using' declaration (or use TaskScope.RunAsync) so spawned tasks cannot leak.")]
public sealed class TaskScope : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _token;
    private readonly Lock _gate = new();
    private readonly List<Task> _tasks = [];
    private Exception? _firstFailure;
    private List<DisposeWaiter>? _disposeWaiters;
    private int _spawningCount;
    private int _activeCancels;
    private bool _cancelRequested;
    private bool _disposeStarted;
    private bool _disposeCompleted;
    private bool _disposed;
    private bool _awaited;
    private bool _suppressDisposeRethrow;

    /// <summary>
    /// Initializes a new <see cref="TaskScope"/> optionally linked to a parent <paramref name="cancellationToken"/>.
    /// </summary>
    /// <param name="cancellationToken">An optional parent token whose cancellation propagates to all child tasks.</param>
    public TaskScope(CancellationToken cancellationToken = default)
    {
        _cts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        _token = _cts.Token;
    }

    /// <summary>
    /// Gets the cooperative <see cref="CancellationToken"/> shared by all child tasks in this scope.
    /// Cancelled automatically when the parent token cancels, when any sibling task faults,
    /// when <see cref="Cancel"/> is called, or when the scope exits early.
    /// </summary>
    public CancellationToken Token => _token;

    /// <summary>
    /// Creates a new <see cref="TaskScope"/> and executes <paramref name="body"/> within it,
    /// awaiting all spawned tasks (or cancelling and draining them on failure) before returning.
    /// </summary>
    /// <param name="body">The async delegate that spawns child work on the scope.</param>
    /// <param name="cancellationToken">An optional parent cancellation token.</param>
    /// <returns>A task that completes when <paramref name="body"/> and all spawned child tasks have finished.</returns>
    public static async Task RunAsync(Func<TaskScope, Task> body, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        cancellationToken.ThrowIfCancellationRequested();

        await using var scope = new TaskScope(cancellationToken);
        try
        {
            await body(scope);
        }
        catch (OperationCanceledException oce) when (cancellationToken.IsCancellationRequested && oce.CancellationToken == scope.Token)
        {
            scope._suppressDisposeRethrow = true;
            scope.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            scope._suppressDisposeRethrow = true;
            scope.Cancel();
            throw;
        }

        await scope.WaitAllAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Spawns a child task tracked by this scope. If the child throws a non-cancellation exception,
    /// all sibling tasks in the scope are immediately signalled via <see cref="Token"/>.
    /// </summary>
    /// <param name="work">The asynchronous work delegate receiving the scope's <see cref="Token"/>.</param>
    /// <returns>The tracked <see cref="Task"/> representing the child operation.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the scope has already been disposed.</exception>
    public Task Spawn(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _awaited = false;
            _spawningCount++;
        }

        Task? tracked = null;
        try
        {
            tracked = RunTrackedAsync(work, _token);
            return tracked;
        }
        finally
        {
            lock (_gate)
            {
                if (tracked is not null)
                {
                    _tasks.Add(tracked);
                }

                _spawningCount--;
            }
        }
    }

    /// <summary>
    /// Spawns a result-producing child task tracked by this scope. If the child throws a non-cancellation
    /// exception, all sibling tasks in the scope are immediately signalled via <see cref="Token"/>.
    /// </summary>
    /// <typeparam name="T">The result type produced by the child task.</typeparam>
    /// <param name="work">The asynchronous work delegate receiving the scope's <see cref="Token"/>.</param>
    /// <returns>The tracked <see cref="Task{TResult}"/> representing the child operation.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the scope has already been disposed.</exception>
    public Task<T> Spawn<T>(Func<CancellationToken, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _awaited = false;
            _spawningCount++;
        }

        Task<T>? tracked = null;
        try
        {
            tracked = RunTrackedAsync(work, _token);
            return tracked;
        }
        finally
        {
            lock (_gate)
            {
                if (tracked is not null)
                {
                    _tasks.Add(tracked);
                }

                _spawningCount--;
            }
        }
    }

    /// <summary>
    /// Cooperatively cancels all tasks running inside this scope.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? ctsToCancel = null;
        lock (_gate)
        {
            if (!_disposed && !_cancelRequested)
            {
                _cancelRequested = true;
                _activeCancels++;
                ctsToCancel = _cts;
            }
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            finally
            {
                lock (_gate)
                {
                    _activeCancels--;
                }
            }
        }
    }

    /// <summary>
    /// Awaits all tasks spawned in this scope (including tasks spawned dynamically by children)
    /// and rethrows the first non-cancellation failure if any child faulted.
    /// </summary>
    public async ValueTask WaitAllAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        await DrainAllTasksAsync();
        lock (_gate)
        {
            _awaited = true;
        }

        Exception? failure = Volatile.Read(ref _firstFailure);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Cancels any still-running tasks (if <see cref="WaitAllAsync"/> was not called),
    /// awaits all spawned tasks so none leak past the scope boundary, and disposes resources.
    /// Concurrent callers share the same drain operation so none can observe leaked children.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeCompleted)
            {
                return ValueTask.CompletedTask;
            }

            if (_disposeStarted)
            {
                var waiter = new DisposeWaiter();
                _disposeWaiters ??= [];
                _disposeWaiters.Add(waiter);
                return waiter.AsValueTask();
            }

            _disposeStarted = true;
        }

        return DisposeCoreAsync();
    }

    private async ValueTask DisposeCoreAsync()
    {
        Exception? thrown = null;
        try
        {
            bool wasAwaited;
            lock (_gate)
            {
                wasAwaited = _awaited;
            }

            if (!wasAwaited)
            {
                Cancel();
            }

            await DrainAllTasksAsync(markDisposedWhenEmpty: true);

            _cts.Dispose();

            bool shouldRethrow;
            lock (_gate)
            {
                shouldRethrow = !_awaited && !_suppressDisposeRethrow;
            }

            if (shouldRethrow)
            {
                Exception? failure = Volatile.Read(ref _firstFailure);
                if (failure is not null)
                {
                    thrown = failure;
                    ExceptionDispatchInfo.Throw(failure);
                }
            }
        }
        finally
        {
            List<DisposeWaiter>? waiters;
            lock (_gate)
            {
                _disposeCompleted = true;
                waiters = _disposeWaiters;
                _disposeWaiters = null;
            }

            if (waiters is not null)
            {
                foreach (DisposeWaiter waiter in waiters)
                {
                    if (thrown is not null)
                    {
                        waiter.SetException(thrown);
                    }
                    else
                    {
                        waiter.SetResult();
                    }
                }
            }
        }
    }

    private sealed class DisposeWaiter : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ValueTask AsValueTask() => new(this, _core.Version);

        public void SetResult() => _core.SetResult(true);

        public void SetException(Exception exception) => _core.SetException(exception);

        void IValueTaskSource.GetResult(short token) => _ = _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    private async Task RunTrackedAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        try
        {
            await work(token);
        }
        catch (OperationCanceledException oce) when (IsScopeCancellation(oce, token))
        {
            return;
        }
        catch (Exception ex)
        {
            RecordFailureAndCancelSiblings(ex);
            throw;
        }
    }

    private async Task<T> RunTrackedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token)
    {
        try
        {
            return await work(token);
        }
        catch (OperationCanceledException oce) when (IsScopeCancellation(oce, token))
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailureAndCancelSiblings(ex);
            throw;
        }
    }

    private static bool IsScopeCancellation(OperationCanceledException oce, CancellationToken scopeToken)
    {
        return scopeToken.IsCancellationRequested
            && (oce.CancellationToken == scopeToken || oce.CancellationToken == CancellationToken.None);
    }

    private void RecordFailureAndCancelSiblings(Exception ex)
    {
        Interlocked.CompareExchange(ref _firstFailure, ex, null);
        Cancel();
    }

    private async ValueTask DrainAllTasksAsync(bool markDisposedWhenEmpty = false)
    {
        int processed = 0;
        while (true)
        {
            Task[]? batch = null;
            bool waitForSpawners = false;
            lock (_gate)
            {
                if (processed < _tasks.Count)
                {
                    batch = [.. _tasks.Skip(processed)];
                    processed = _tasks.Count;
                }
                else if (_spawningCount > 0 || (markDisposedWhenEmpty && _activeCancels > 0))
                {
                    waitForSpawners = true;
                }
                else
                {
                    if (markDisposedWhenEmpty)
                    {
                        _disposed = true;
                    }

                    break;
                }
            }

            if (waitForSpawners || batch is null)
            {
                await Task.Yield();
                continue;
            }

            foreach (Task task in batch)
            {
                try
                {
                    await task;
                }
                catch (OperationCanceledException oce) when (IsScopeCancellation(oce, _token))
                {
                    continue;
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _firstFailure, ex, null);
                }
            }
        }
    }
}
