using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// An async-capable data-owning mutual exclusion primitive inspired by <c>tokio::sync::Mutex&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a bounded pooled <see cref="IValueTaskSource{TResult}"/>
/// intrusive FIFO waiter queue for zero-allocation contended steady state (O(1) unlink on cancellation),
/// acquisition-token-guarded <see cref="AsyncMutexGuard{T}"/> release (preventing stale copied guards
/// from releasing another holder's lock), cleanly faults queued waiters on <see cref="Dispose"/>,
/// and never throws from guard disposal.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncMutex<T> : IDisposable
{
    private const int MaxPooledWaiters = 32;

    private readonly Lock _gate = new();
    private WaiterQueue<Waiter> _queue;
    private WaiterPool<Waiter> _pool;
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
    /// Uses a zero-allocation fast path when uncontended and recycles waiter nodes under contention.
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
        short leaseToken;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_locked && _queue.IsEmpty)
            {
                _locked = true;
                ulong token = ++_nextToken;
                Volatile.Write(ref _holderToken, token);
                return ValueTask.FromResult(new AsyncMutexGuard<T>(this, token));
            }

            waiter = RentWaiterLocked(out leaseToken);
            _queue.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask(leaseToken);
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

            if (!_locked && _queue.IsEmpty)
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
        Waiter? abandonedHead = null;
        Waiter? abandonedTail = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pool.Clear();

            while (_queue.Head is { } waiter)
            {
                _queue.Remove(waiter);
                if (!waiter.Done)
                {
                    waiter.Done = true;
                    waiter.PendingRegistration = waiter.Registration;
                    waiter.PendingHasRegistration = waiter.HasRegistration;
                    waiter.Registration = default;
                    waiter.HasRegistration = false;
                    waiter.NextWake = null;

                    if (abandonedTail is not null)
                    {
                        abandonedTail.NextWake = waiter;
                    }
                    else
                    {
                        abandonedHead = waiter;
                    }

                    abandonedTail = waiter;
                }
            }
        }

        Waiter? current = abandonedHead;
        while (current is not null)
        {
            Waiter? next = current.NextWake;
            CancellationTokenRegistration reg = current.PendingRegistration;
            bool hasReg = current.PendingHasRegistration;
            current.NextWake = null;
            current.PendingRegistration = default;
            current.PendingHasRegistration = false;

            if (hasReg && !reg.Unregister())
            {
                current.DisablePooling();
            }

            current.CompleteException(new ObjectDisposedException(nameof(AsyncMutex<>)));
            current = next;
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
        ulong currentToken = token;
        while (true)
        {
            Waiter? next = null;
            ulong nextToken = 0;
            CancellationTokenRegistration reg = default;
            bool hasReg = false;

            lock (_gate)
            {
                if (!_locked || _holderToken != currentToken)
                {
                    return;
                }

                while (!_disposed && _queue.Head is { } candidate)
                {
                    _queue.Remove(candidate);
                    if (!candidate.Done)
                    {
                        candidate.Done = true;
                        reg = candidate.Registration;
                        hasReg = candidate.HasRegistration;
                        candidate.Registration = default;
                        candidate.HasRegistration = false;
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
                    return;
                }
            }

            if (hasReg && !reg.Unregister())
            {
                next.DisablePooling();
            }

            if (next.Grant(this, nextToken))
            {
                return;
            }

            // Delivery failed (e.g., waiter's SynchronizationContext.Post or TaskScheduler.QueueTask threw
            // before consuming the guard). Reclaim nextToken and hand off to the next healthy waiter.
            currentToken = nextToken;
        }
    }

    private Waiter RentWaiterLocked(out short leaseToken)
    {
        if (!_pool.TryPop(out Waiter? waiter) || waiter is null)
        {
            waiter = new Waiter(this);
        }

        waiter.Done = false;
        waiter.HasRegistration = false;
        waiter.Registration = default;
        waiter.PendingHasRegistration = false;
        waiter.PendingRegistration = default;
        waiter.NextWake = null;
        leaseToken = waiter.Activate();
        return waiter;
    }

    private void ReturnWaiter(Waiter waiter)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pool.TryPush(waiter, MaxPooledWaiters);
        }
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
                waiter.HasRegistration = true;
            }
        }

        if (alreadyDone && !reg.Unregister())
        {
            waiter.DisablePooling();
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
                waiter.Registration = default;
                waiter.HasRegistration = false;
                _queue.Remove(waiter);
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            waiter.DisablePooling();
            waiter.CompleteException(new OperationCanceledException(ct));
        }
    }

    private sealed class Waiter(AsyncMutex<T> owner)
        : IValueTaskSource<AsyncMutexGuard<T>>, IPooledWaiter, IPooledWaiterNode<Waiter>, IWaiterQueueNode<Waiter>
    {
        private PooledWaiterState<AsyncMutexGuard<T>> _vts = new();

        public AsyncMutex<T> Owner { get; } = owner;

        public Waiter? Prev { get; set; }

        public Waiter? Next { get; set; }

        public Waiter? NextWake { get; set; }

        public Waiter? PoolNext { get; set; }

        public bool InQueue { get; set; }

        public bool Done { get; set; }

        public bool HasRegistration { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public bool PendingHasRegistration { get; set; }

        public CancellationTokenRegistration PendingRegistration { get; set; }

        public short Activate() => _vts.Activate();

        public void DisablePooling() => _vts.DisablePooling();

        public ValueTask<AsyncMutexGuard<T>> AsValueTask(short token) => new(this, token);

        public bool Grant(AsyncMutex<T> owner, ulong token) => _vts.CompleteResult(new AsyncMutexGuard<T>(owner, token), this);

        public void CompleteException(Exception exception) => _vts.CompleteException(exception, this);

        void IPooledWaiter.ReturnToPool() => Owner.ReturnWaiter(this);

        AsyncMutexGuard<T> IValueTaskSource<AsyncMutexGuard<T>>.GetResult(short token) => _vts.GetResult(token, this);

        ValueTaskSourceStatus IValueTaskSource<AsyncMutexGuard<T>>.GetStatus(short token) => _vts.GetStatus(token);

        void IValueTaskSource<AsyncMutexGuard<T>>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _vts.OnCompleted(continuation, state, token, flags, this);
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
