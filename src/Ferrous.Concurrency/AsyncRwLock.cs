using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// A writer-fair, async-capable data-owning reader-writer lock inspired by <c>tokio::sync::RwLock&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a bounded pooled <see cref="IValueTaskSource{TResult}"/>
/// intrusive FIFO waiter queue for zero-allocation contended steady state (O(1) unlink on cancellation),
/// acquisition-token-guarded <see cref="AsyncReadGuard{T}"/> and <see cref="AsyncWriteGuard{T}"/> release
/// (preventing stale copied guards from breaking exclusion or corrupting reader counts), never blocks
/// ThreadPool threads on release, and prevents writer starvation.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncRwLock<T> : IDisposable
{
    private const int MaxPooledWaiters = 32;

    private readonly Lock _gate = new();
    private WaiterQueue<AsyncRwLockWaiter<T>> _queue;
    private WaiterPool<AsyncRwReadWaiter<T>> _readPool;
    private WaiterPool<AsyncRwWriteWaiter<T>> _writePool;
    private int _state; // 0 = unlocked, >0 = active readers, -1 = active writer
    private ulong _nextToken;
    private ulong _writeToken;
    private ulong _singleReaderToken;
    private HashSet<ulong>? _activeReaderTokens;
    private T _value;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="AsyncRwLock{T}"/> owning <paramref name="initialValue"/>.</summary>
    public AsyncRwLock(T initialValue)
    {
        _value = initialValue;
    }

    /// <summary>Asynchronously acquires shared read access.</summary>
    [MustUse("Await and dispose the AsyncReadGuard to release the read lock.")]
    public ValueTask<AsyncReadGuard<T>> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AsyncReadGuard<T>>(cancellationToken);
        }

        AsyncRwReadWaiter<T> waiter;
        short leaseToken;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state >= 0 && _queue.IsEmpty)
            {
                ulong token = AcquireReadTokenLocked();
                return ValueTask.FromResult(new AsyncReadGuard<T>(this, token));
            }

            waiter = RentReadWaiterLocked(out leaseToken);
            _queue.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask(leaseToken);
    }

    /// <summary>Asynchronously acquires exclusive write access.</summary>
    [MustUse("Await and dispose the AsyncWriteGuard to release the write lock.")]
    public ValueTask<AsyncWriteGuard<T>> WriteAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AsyncWriteGuard<T>>(cancellationToken);
        }

        AsyncRwWriteWaiter<T> waiter;
        short leaseToken;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state == 0 && _queue.IsEmpty)
            {
                _state = -1;
                ulong token = ++_nextToken;
                Volatile.Write(ref _writeToken, token);
                return ValueTask.FromResult(new AsyncWriteGuard<T>(this, token));
            }

            waiter = RentWriteWaiterLocked(out leaseToken);
            _queue.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask(leaseToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AsyncRwLockWaiter<T>? abandonedHead = null;
        AsyncRwLockWaiter<T>? abandonedTail = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _readPool.Clear();
            _writePool.Clear();

            while (_queue.Head is { } waiter)
            {
                _queue.Remove(waiter);
                if (!waiter.Done)
                {
                    waiter.PrepareForWake(ref abandonedHead, ref abandonedTail);
                }
            }
        }

        DrainWaiters(abandonedHead, faultAsDisposed: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly T GetReadValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(!IsReadTokenActive(token), typeof(AsyncReadGuard<T>));
        return ref _value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetWriteValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(token == 0 || Volatile.Read(ref _writeToken) != token, typeof(AsyncWriteGuard<T>));
        return ref _value;
    }

    internal void ReleaseRead(ulong token)
    {
        AsyncRwLockWaiter<T>? wakeHead = null;
        lock (_gate)
        {
            if (!TryReleaseReadTokenLocked(token))
            {
                return;
            }

            if (_state == 0 && !_disposed)
            {
                wakeHead = CollectReadyWaitersLocked();
            }
        }

        DrainWaiters(wakeHead, faultAsDisposed: false);
    }

    internal void ReleaseWrite(ulong token)
    {
        AsyncRwLockWaiter<T>? wakeHead = null;
        lock (_gate)
        {
            if (_state != -1 || _writeToken != token)
            {
                return;
            }

            _state = 0;
            Volatile.Write(ref _writeToken, 0);
            if (!_disposed)
            {
                wakeHead = CollectReadyWaitersLocked();
            }
        }

        DrainWaiters(wakeHead, faultAsDisposed: false);
    }

    internal void ReturnReadWaiter(AsyncRwReadWaiter<T> waiter)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _readPool.TryPush(waiter, MaxPooledWaiters);
            }
        }
    }

    internal void ReturnWriteWaiter(AsyncRwWriteWaiter<T> waiter)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _writePool.TryPush(waiter, MaxPooledWaiters);
            }
        }
    }

    private bool IsReadTokenActive(ulong token)
    {
        if (token == 0)
        {
            return false;
        }

        if (Volatile.Read(ref _singleReaderToken) == token)
        {
            return true;
        }

        lock (_gate)
        {
            return _state > 0
                && (_singleReaderToken == token
                    || (_activeReaderTokens is not null && _activeReaderTokens.Contains(token)));
        }
    }

    private AsyncRwReadWaiter<T> RentReadWaiterLocked(out short leaseToken)
    {
        if (!_readPool.TryPop(out AsyncRwReadWaiter<T>? waiter) || waiter is null)
        {
            waiter = new AsyncRwReadWaiter<T>(this);
        }

        waiter.ResetFields();
        leaseToken = waiter.Activate();
        return waiter;
    }

    private AsyncRwWriteWaiter<T> RentWriteWaiterLocked(out short leaseToken)
    {
        if (!_writePool.TryPop(out AsyncRwWriteWaiter<T>? waiter) || waiter is null)
        {
            waiter = new AsyncRwWriteWaiter<T>(this);
        }

        waiter.ResetFields();
        leaseToken = waiter.Activate();
        return waiter;
    }

    private ulong AcquireReadTokenLocked()
    {
        ulong token = ++_nextToken;
        if (_state == 0)
        {
            _state = 1;
            Volatile.Write(ref _singleReaderToken, token);
            return token;
        }

        _activeReaderTokens ??= [];
        if (_singleReaderToken != 0)
        {
            _ = _activeReaderTokens.Add(_singleReaderToken);
            Volatile.Write(ref _singleReaderToken, 0);
        }

        _ = _activeReaderTokens.Add(token);
        _state++;
        return token;
    }

    private bool TryReleaseReadTokenLocked(ulong token)
    {
        if (_state <= 0 || token == 0)
        {
            return false;
        }

        if (_singleReaderToken == token)
        {
            Volatile.Write(ref _singleReaderToken, 0);
            _state--;
            return true;
        }

        if (_activeReaderTokens is not null && _activeReaderTokens.Remove(token))
        {
            _state--;
            return true;
        }

        return false;
    }

    private void RegisterCancellation(AsyncRwLockWaiter<T> waiter, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        CancellationTokenRegistration reg = cancellationToken.UnsafeRegister(
            static (state, ct) =>
            {
                if (state is AsyncRwLockWaiter<T> w)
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

    private void OnWaiterCanceled(AsyncRwLockWaiter<T> waiter, CancellationToken ct)
    {
        bool shouldCancel = false;
        AsyncRwLockWaiter<T>? wakeHead = null;

        lock (_gate)
        {
            if (!waiter.Done)
            {
                waiter.Done = true;
                waiter.Registration = default;
                waiter.HasRegistration = false;
                _queue.Remove(waiter);
                shouldCancel = true;
                if (!_disposed)
                {
                    wakeHead = CollectReadyWaitersLocked();
                }
            }
        }

        try
        {
            if (shouldCancel)
            {
                waiter.DisablePooling();
                waiter.CompleteException(new OperationCanceledException(ct));
            }
        }
        finally
        {
            DrainWaiters(wakeHead, faultAsDisposed: false);
        }
    }

    private AsyncRwLockWaiter<T>? CollectReadyWaitersLocked()
    {
        AsyncRwLockWaiter<T>? wakeHead = null;
        AsyncRwLockWaiter<T>? wakeTail = null;

        while (_queue.Head is { } head)
        {
            if (head.Done)
            {
                _queue.Remove(head);
                continue;
            }

            if (head.IsWriter)
            {
                if (_state != 0)
                {
                    break;
                }

                _queue.Remove(head);
                _state = -1;
                ulong writeToken = ++_nextToken;
                Volatile.Write(ref _writeToken, writeToken);
                head.GrantedToken = writeToken;
                head.PrepareForWake(ref wakeHead, ref wakeTail);
                break;
            }

            if (_state < 0)
            {
                break;
            }

            _queue.Remove(head);
            head.GrantedToken = AcquireReadTokenLocked();
            head.PrepareForWake(ref wakeHead, ref wakeTail);
        }

        return wakeHead;
    }

    private void DrainWaiters(AsyncRwLockWaiter<T>? wakeHead, bool faultAsDisposed)
    {
        AsyncRwLockWaiter<T>? current = wakeHead;
        while (current is not null)
        {
            AsyncRwLockWaiter<T>? next = current.NextWake;
            CancellationTokenRegistration reg = current.PendingRegistration;
            bool hasReg = current.PendingHasRegistration;
            ulong grantedToken = current.GrantedToken;
            bool isWriter = current.IsWriter;
            current.NextWake = null;
            current.PendingRegistration = default;
            current.PendingHasRegistration = false;
            current.GrantedToken = 0;

            if (hasReg && !reg.Unregister())
            {
                current.DisablePooling();
            }

            if (faultAsDisposed)
            {
                current.CompleteException(new ObjectDisposedException(nameof(AsyncRwLock<>)));
            }
            else if (!current.Grant(this, grantedToken))
            {
                AsyncRwLockWaiter<T>? more = ReclaimFailedGrant(isWriter, grantedToken);
                if (more is not null)
                {
                    next = AsyncRwLockWaiter<T>.AppendWakeList(next, more);
                }
            }

            current = next;
        }
    }

    private AsyncRwLockWaiter<T>? ReclaimFailedGrant(bool isWriter, ulong token)
    {
        lock (_gate)
        {
            if (isWriter)
            {
                if (_state != -1 || _writeToken != token)
                {
                    return null;
                }

                _state = 0;
                Volatile.Write(ref _writeToken, 0);
            }
            else if (!TryReleaseReadTokenLocked(token))
            {
                return null;
            }

            return _state == 0 && !_disposed ? CollectReadyWaitersLocked() : null;
        }
    }
}
