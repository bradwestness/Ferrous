using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// A writer-fair, async-capable data-owning reader-writer lock inspired by <c>tokio::sync::RwLock&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a single-allocation <see cref="IValueTaskSource{TResult}"/>
/// intrusive FIFO waiter queue under contention (O(1) unlink on cancellation), acquisition-token-guarded
/// <see cref="AsyncReadGuard{T}"/> and <see cref="AsyncWriteGuard{T}"/> release (preventing stale copied guards
/// from breaking exclusion or corrupting reader counts), never blocks ThreadPool threads on release,
/// and prevents writer starvation.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncRwLock<T> : IDisposable
{
    private readonly Lock _gate = new();
    private Waiter? _head;
    private Waiter? _tail;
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

        ReadWaiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state >= 0 && _head is null)
            {
                ulong token = AcquireReadTokenLocked();
                return ValueTask.FromResult(new AsyncReadGuard<T>(this, token));
            }

            waiter = new ReadWaiter(this);
            EnqueueLocked(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask();
    }

    /// <summary>Asynchronously acquires exclusive write access.</summary>
    [MustUse("Await and dispose the AsyncWriteGuard to release the write lock.")]
    public ValueTask<AsyncWriteGuard<T>> WriteAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AsyncWriteGuard<T>>(cancellationToken);
        }

        WriteWaiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state == 0 && _head is null)
            {
                _state = -1;
                ulong token = ++_nextToken;
                Volatile.Write(ref _writeToken, token);
                return ValueTask.FromResult(new AsyncWriteGuard<T>(this, token));
            }

            waiter = new WriteWaiter(this);
            EnqueueLocked(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return waiter.AsValueTask();
    }

    /// <inheritdoc />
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
                waiter.SetException(new ObjectDisposedException(nameof(AsyncRwLock<>)));
            }
        }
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

    internal void ReleaseRead(ulong token)
    {
        List<Waiter>? toWake = null;
        lock (_gate)
        {
            if (!TryReleaseReadTokenLocked(token))
            {
                return;
            }

            if (_state == 0 && !_disposed)
            {
                toWake = CollectReadyWaitersLocked();
            }
        }

        CompleteWaiters(toWake);
    }

    internal void ReleaseWrite(ulong token)
    {
        List<Waiter>? toWake = null;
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
                toWake = CollectReadyWaitersLocked();
            }
        }

        CompleteWaiters(toWake);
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
        List<Waiter>? toWake = null;

        lock (_gate)
        {
            if (!waiter.Done)
            {
                waiter.Done = true;
                RemoveLocked(waiter);
                shouldCancel = true;
                if (!_disposed)
                {
                    toWake = CollectReadyWaitersLocked();
                }
            }
        }

        if (shouldCancel)
        {
            waiter.SetException(new OperationCanceledException(ct));
        }

        CompleteWaiters(toWake);
    }

    private List<Waiter>? CollectReadyWaitersLocked()
    {
        List<Waiter>? granted = null;

        while (_head is { } head)
        {
            if (head.Done)
            {
                RemoveLocked(head);
                continue;
            }

            if (head.IsWriter)
            {
                if (_state != 0)
                {
                    break;
                }

                RemoveLocked(head);
                head.Done = true;
                _state = -1;
                ulong writeToken = ++_nextToken;
                Volatile.Write(ref _writeToken, writeToken);
                head.GrantedToken = writeToken;
                granted ??= [];
                granted.Add(head);
                break;
            }

            if (_state < 0)
            {
                break;
            }

            RemoveLocked(head);
            head.Done = true;
            head.GrantedToken = AcquireReadTokenLocked();
            granted ??= [];
            granted.Add(head);
        }

        return granted;
    }

    private void CompleteWaiters(List<Waiter>? waiters)
    {
        if (waiters is null)
        {
            return;
        }

        foreach (Waiter waiter in waiters)
        {
            _ = waiter.Registration.Unregister();
            waiter.Grant(this);
        }
    }

    private abstract class Waiter(AsyncRwLock<T> owner, bool isWriter)
    {
        public AsyncRwLock<T> Owner { get; } = owner;

        public bool IsWriter { get; } = isWriter;

        public Waiter? Prev { get; set; }

        public Waiter? Next { get; set; }

        public bool InQueue { get; set; }

        public bool Done { get; set; }

        public ulong GrantedToken { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public abstract void Grant(AsyncRwLock<T> owner);

        public abstract void SetException(Exception exception);
    }

    private sealed class ReadWaiter(AsyncRwLock<T> owner) : Waiter(owner, isWriter: false), IValueTaskSource<AsyncReadGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncReadGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ValueTask<AsyncReadGuard<T>> AsValueTask() => new(this, _core.Version);

        public override void Grant(AsyncRwLock<T> owner) => _core.SetResult(new AsyncReadGuard<T>(owner, GrantedToken));

        public override void SetException(Exception exception) => _core.SetException(exception);

        AsyncReadGuard<T> IValueTaskSource<AsyncReadGuard<T>>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<AsyncReadGuard<T>>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<AsyncReadGuard<T>>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class WriteWaiter(AsyncRwLock<T> owner) : Waiter(owner, isWriter: true), IValueTaskSource<AsyncWriteGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncWriteGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ValueTask<AsyncWriteGuard<T>> AsValueTask() => new(this, _core.Version);

        public override void Grant(AsyncRwLock<T> owner) => _core.SetResult(new AsyncWriteGuard<T>(owner, GrantedToken));

        public override void SetException(Exception exception) => _core.SetException(exception);

        AsyncWriteGuard<T> IValueTaskSource<AsyncWriteGuard<T>>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<AsyncWriteGuard<T>>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<AsyncWriteGuard<T>>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>
/// Async shared read guard for <see cref="AsyncRwLock{T}"/>.
/// Carries a unique acquisition token so disposing a stale copy can never decrement another reader's count.
/// </summary>
[MustUse("Dispose the AsyncReadGuard to release the read lock.")]
public struct AsyncReadGuard<T> : IDisposable
{
    private AsyncRwLock<T>? _lock;
    private readonly ulong _token;

    internal AsyncReadGuard(AsyncRwLock<T> rwLock, ulong token)
    {
        _lock = rwLock;
        _token = token;
    }

    /// <summary>Gets a read-only managed reference to the protected value.</summary>
    public readonly ref readonly T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            AsyncRwLock<T>? rw = _lock;
            ObjectDisposedException.ThrowIf(rw is null, typeof(AsyncReadGuard<T>));
            return ref rw.GetReadValueRef(_token);
        }
    }

    /// <summary>Releases the shared read lock.</summary>
    public void Dispose()
    {
        AsyncRwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ReleaseRead(_token);
        }
    }
}

/// <summary>
/// Async exclusive write guard for <see cref="AsyncRwLock{T}"/>.
/// Carries a unique acquisition token so disposing a stale copy can never release another writer's lock.
/// </summary>
[MustUse("Dispose the AsyncWriteGuard to release the write lock.")]
public struct AsyncWriteGuard<T> : IDisposable
{
    private AsyncRwLock<T>? _lock;
    private readonly ulong _token;

    internal AsyncWriteGuard(AsyncRwLock<T> rwLock, ulong token)
    {
        _lock = rwLock;
        _token = token;
    }

    /// <summary>Gets a mutable managed reference to the protected value.</summary>
    public readonly ref T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            AsyncRwLock<T>? rw = _lock;
            ObjectDisposedException.ThrowIf(rw is null, typeof(AsyncWriteGuard<T>));
            return ref rw.GetWriteValueRef(_token);
        }
    }

    /// <summary>Releases the exclusive write lock.</summary>
    public void Dispose()
    {
        AsyncRwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ReleaseWrite(_token);
        }
    }
}
