using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// An async-capable data-owning mutual exclusion primitive inspired by <c>tokio::sync::Mutex&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a single-allocation <see cref="IValueTaskSource{TResult}"/>
/// FIFO waiter queue under contention, cleanly faults queued waiters on <see cref="Dispose"/>,
/// and never throws from guard disposal.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncMutex<T> : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Queue<Waiter> _waiters = new();
    private T _value;
    private bool _locked;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="AsyncMutex{T}"/> owning <paramref name="initialValue"/>.
    /// </summary>
    /// <param name="initialValue">The initial protected value.</param>
    public AsyncMutex(T initialValue)
    {
        _value = initialValue;
    }

    /// <summary>
    /// Asynchronously acquires the mutex and returns an <see cref="AsyncMutexGuard{T}"/>.
    /// Uses a zero-allocation fast path when uncontended.
    /// </summary>
    /// <param name="cancellationToken">A token to observe while waiting to acquire the mutex.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> producing the acquired <see cref="AsyncMutexGuard{T}"/>.</returns>
    [MustUse("Await and dispose the AsyncMutexGuard (e.g., with 'using var guard = await mutex.LockAsync();').")]
    public ValueTask<AsyncMutexGuard<T>> LockAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AsyncMutexGuard<T>>(cancellationToken);
        }

        Waiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_locked && _waiters.Count == 0)
            {
                _locked = true;
                return ValueTask.FromResult(new AsyncMutexGuard<T>(this));
            }

            waiter = new Waiter();
            _waiters.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask();
    }

    /// <summary>
    /// Attempts to acquire the mutex synchronously without blocking.
    /// </summary>
    /// <param name="guard">
    /// When this method returns <see langword="true"/>, contains the acquired <see cref="AsyncMutexGuard{T}"/>;
    /// otherwise, the default (unacquired) guard.
    /// </param>
    /// <returns><see langword="true"/> if the lock was acquired; otherwise, <see langword="false"/>.</returns>
    [MustUse("Check whether TryLock succeeded and dispose the guard if acquired.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryLock(out AsyncMutexGuard<T> guard)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_locked && _waiters.Count == 0)
            {
                _locked = true;
                guard = new AsyncMutexGuard<T>(this);
                return true;
            }
        }

        guard = default;
        return false;
    }

    /// <summary>
    /// Marks the mutex as disposed and faults any queued waiters with <see cref="ObjectDisposedException"/>.
    /// Active guards may still be disposed safely afterward.
    /// </summary>
    public void Dispose()
    {
        List<Waiter>? abandoned = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            while (_waiters.Count > 0)
            {
                Waiter waiter = _waiters.Dequeue();
                if (!waiter.Done)
                {
                    waiter.Done = true;
                    abandoned ??= [];
                    abandoned.Add(waiter);
                }
            }
        }

        if (abandoned is not null)
        {
            foreach (Waiter waiter in abandoned)
            {
                waiter.Registration.Dispose();
                waiter.SetException(new ObjectDisposedException(nameof(AsyncMutex<>)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef() => ref _value;

    internal void Release()
    {
        Waiter? next = null;
        lock (_gate)
        {
            if (!_locked)
            {
                return;
            }

            while (!_disposed && _waiters.Count > 0)
            {
                Waiter candidate = _waiters.Dequeue();
                if (!candidate.Done)
                {
                    candidate.Done = true;
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                _locked = false;
            }
        }

        if (next is not null)
        {
            next.Registration.Dispose();
            next.SetResult(new AsyncMutexGuard<T>(this));
        }
    }

    private void RegisterCancellation(Waiter waiter, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        CancellationTokenRegistration reg = cancellationToken.Register(
            static (state, ct) =>
            {
                if (state is (AsyncMutex<T> self, Waiter w))
                {
                    self.OnWaiterCanceled(w, ct);
                }
            },
            (this, waiter));

        bool alreadyDone;
        lock (_gate)
        {
            alreadyDone = waiter.Done;
            if (!alreadyDone)
            {
                waiter.Registration = reg;
            }
        }

        if (alreadyDone)
        {
            reg.Dispose();
        }
    }

    private void OnWaiterCanceled(Waiter waiter, CancellationToken ct)
    {
        bool shouldCancel = false;
        lock (_gate)
        {
            if (!waiter.Done)
            {
                waiter.Done = true;
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            waiter.Registration.Dispose();
            waiter.SetException(new OperationCanceledException(ct));
        }
    }

    private sealed class Waiter : IValueTaskSource<AsyncMutexGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncMutexGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public bool Done { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public ValueTask<AsyncMutexGuard<T>> AsValueTask() => new(this, _core.Version);

        public void SetResult(AsyncMutexGuard<T> guard) => _core.SetResult(guard);

        public void SetException(Exception exception) => _core.SetException(exception);

        AsyncMutexGuard<T> IValueTaskSource<AsyncMutexGuard<T>>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<AsyncMutexGuard<T>>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<AsyncMutexGuard<T>>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>
/// A RAII guard providing exclusive access to the value owned by an <see cref="AsyncMutex{T}"/>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
[MustUse("Dispose the AsyncMutexGuard (e.g., with 'using var guard = await mutex.LockAsync();') to release the lock.")]
public struct AsyncMutexGuard<T> : IDisposable
{
    private AsyncMutex<T>? _mutex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal AsyncMutexGuard(AsyncMutex<T> mutex)
    {
        _mutex = mutex;
    }

    /// <summary>
    /// Gets a managed reference to the protected value.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if this guard has already been disposed or is uninitialized.</exception>
    public readonly ref T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_mutex is null, nameof(AsyncMutexGuard<>));
            return ref _mutex.GetValueRef();
        }
    }

    /// <summary>
    /// Releases the underlying <see cref="AsyncMutex{T}"/> lock. Safe to call more than once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        AsyncMutex<T>? mutex = _mutex;
        if (mutex is not null)
        {
            _mutex = null;
            mutex.Release();
        }
    }
}
