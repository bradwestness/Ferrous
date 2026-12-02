using System.Runtime.ExceptionServices;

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
    private readonly Lock _gate = new();
    private readonly List<Task> _tasks = [];
    private Exception? _firstFailure;
    private int _spawningCount;
    private int _activeCancels;
    private int _disposeStarted;
    private bool _cancelRequested;
    private bool _disposed;
    private bool _awaited;

    /// <summary>
    /// Initializes a new <see cref="TaskScope"/> optionally linked to a parent <paramref name="cancellationToken"/>.
    /// </summary>
    /// <param name="cancellationToken">An optional parent token whose cancellation propagates to all child tasks.</param>
    public TaskScope(CancellationToken cancellationToken = default)
    {
        _cts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
    }

    /// <summary>
    /// Gets the cooperative <see cref="CancellationToken"/> shared by all child tasks in this scope.
    /// Cancelled automatically when the parent token cancels, when any sibling task faults,
    /// when <see cref="Cancel"/> is called, or when the scope exits early.
    /// </summary>
    public CancellationToken Token => _cts.Token;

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
        await using var scope = new TaskScope(cancellationToken);
        try
        {
            await body(scope).ConfigureAwait(false);
        }
        catch
        {
            scope.Cancel();
            throw;
        }

        await scope.WaitAllAsync().ConfigureAwait(false);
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
        CancellationToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token = _cts.Token;
            _spawningCount++;
        }

        Task? tracked = null;
        try
        {
            tracked = RunTrackedAsync(work, token);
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
        CancellationToken token;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token = _cts.Token;
            _spawningCount++;
        }

        Task<T>? tracked = null;
        try
        {
            tracked = RunTrackedAsync(work, token);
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DrainAllTasksAsync().ConfigureAwait(false);
        _awaited = true;

        Exception? failure = Volatile.Read(ref _firstFailure);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Cancels any still-running tasks (if <see cref="WaitAllAsync"/> was not called),
    /// awaits all spawned tasks so none leak past the scope boundary, and disposes resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        if (!_awaited)
        {
            Cancel();
        }

        await DrainAllTasksAsync(markDisposedWhenEmpty: true).ConfigureAwait(false);

        _cts.Dispose();

        if (!_awaited)
        {
            Exception? failure = Volatile.Read(ref _firstFailure);
            if (failure is not null)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
        }
    }

    private async Task RunTrackedAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        try
        {
            await work(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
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
            return await work(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailureAndCancelSiblings(ex);
            throw;
        }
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
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_cancelRequested || _cts.IsCancellationRequested)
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
