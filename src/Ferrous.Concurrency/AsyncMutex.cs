using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// An async-capable data-owning mutual exclusion primitive inspired by <c>tokio::sync::Mutex&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a single-allocation <see cref="IValueTaskSource{TResult}"/>
/// intrusive FIFO waiter queue under contention (O(1) unlink on cancellation), acquisition-token-guarded
/// <see cref="AsyncMutexGuard{T}"/> release (preventing stale copied guards from releasing another holder's lock),
/// cleanly faults queued waiters on <see cref="Dispose"/>, and never throws from guard disposal.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncMutex<T> : IDisposable
{
    private readonly Lock _gate = new();
    private Waiter? _head;
    private Waiter? _tail;
    private T _value;
    private ulong _nextToken;
    private ulong _holderToken;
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

            if (!_locked && _head is null)
            {
                _locked = true;
                ulong token = ++_nextToken;
                Volatile.Write(ref _holderToken, token);
                return ValueTask.FromResult(new AsyncMutexGuard<T>(this, token));
            }

            waiter = new Waiter(this);
            EnqueueLocked(waiter);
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

            if (!_locked && _head is null)
            {
                _locked = true;
                ulong token = ++_nextToken;
                Volatile.Write(ref _holderToken, token);
                guard = new AsyncMutexGuard<T>(this, token);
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
            while (_head is { } waiter)
            {
                RemoveLocked(waiter);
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
                _ = waiter.Registration.Unregister();
                waiter.SetException(new ObjectDisposedException(nameof(AsyncMutex<>)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _holderToken) != token || token == 0, typeof(AsyncMutexGuard<T>));
        return ref _value;
    }

    internal void Release(ulong token)
    {
        Waiter? next = null;
        ulong nextToken = 0;
        lock (_gate)
        {
            if (!_locked || _holderToken != token)
            {
                return;
            }

            while (!_disposed && _head is { } candidate)
            {
                RemoveLocked(candidate);
                if (!candidate.Done)
                {
                    candidate.Done = true;
                    nextToken = ++_nextToken;
                    Volatile.Write(ref _holderToken, nextToken);
                    next = candidate;
                    break;
                }
            }

            if (next is null)
            {
                _locked = false;
                Volatile.Write(ref _holderToken, 0);
            }
        }

        if (next is not null)
        {
            _ = next.Registration.Unregister();
            next.Grant(this, nextToken);
        }
    }

    private void EnqueueLocked(Waiter waiter)
    {
        waiter.Prev = _tail;
        waiter.Next = null;
        waiter.InQueue = true;

        if (_tail is not null)
        {
            _tail.Next = waiter;
        }
        else
        {
            _head = waiter;
        }

        _tail = waiter;
    }

    private void RemoveLocked(Waiter waiter)
    {
        if (!waiter.InQueue)
        {
            return;
        }

        Waiter? prev = waiter.Prev;
        Waiter? next = waiter.Next;

        if (prev is not null)
        {
            prev.Next = next;
        }
        else
        {
            _head = next;
        }

        if (next is not null)
        {
            next.Prev = prev;
        }
        else
        {
            _tail = prev;
        }

        waiter.Prev = null;
        waiter.Next = null;
        waiter.InQueue = false;
    }

    private void RegisterCancellation(Waiter waiter, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        CancellationTokenRegistration reg = cancellationToken.UnsafeRegister(
            static (state, ct) =>
            {
                if (state is Waiter w)
                {
                    w.Owner.OnWaiterCanceled(w, ct);
                }
            },
            waiter);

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
            _ = reg.Unregister();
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
                RemoveLocked(waiter);
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            waiter.SetException(new OperationCanceledException(ct));
        }
    }

    private sealed class Waiter(AsyncMutex<T> owner) : IValueTaskSource<AsyncMutexGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncMutexGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public AsyncMutex<T> Owner { get; } = owner;

        public Waiter? Prev { get; set; }

        public Waiter? Next { get; set; }

        public bool InQueue { get; set; }

        public bool Done { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public ValueTask<AsyncMutexGuard<T>> AsValueTask() => new(this, _core.Version);

        public void Grant(AsyncMutex<T> owner, ulong token) => _core.SetResult(new AsyncMutexGuard<T>(owner, token));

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
/// Carries a unique acquisition token so disposing a stale copy can never release another holder's lock.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
[MustUse("Dispose the AsyncMutexGuard (e.g., with 'using var guard = await mutex.LockAsync();') to release the lock.")]
public struct AsyncMutexGuard<T> : IDisposable
{
    private AsyncMutex<T>? _mutex;
    private readonly ulong _token;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal AsyncMutexGuard(AsyncMutex<T> mutex, ulong token)
    {
        _mutex = mutex;
        _token = token;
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
            AsyncMutex<T>? mutex = _mutex;
            ObjectDisposedException.ThrowIf(mutex is null, typeof(AsyncMutexGuard<T>));
            return ref mutex.GetValueRef(_token);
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
            mutex.Release(_token);
        }
    }
}
