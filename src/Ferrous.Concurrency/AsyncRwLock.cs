using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// A writer-fair, async-capable data-owning reader-writer lock inspired by <c>tokio::sync::RwLock&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, a single-allocation <see cref="IValueTaskSource{TResult}"/>
/// FIFO waiter queue under contention, never blocks ThreadPool threads on release,
/// and prevents writer starvation.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncRwLock<T> : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Queue<Waiter> _waiters = new();
    private int _state; // 0 = unlocked, >0 = active readers, -1 = active writer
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
            if (_state >= 0 && _waiters.Count == 0)
            {
                _state++;
                return ValueTask.FromResult(new AsyncReadGuard<T>(this));
            }

            waiter = new ReadWaiter();
            _waiters.Enqueue(waiter);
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
            if (_state == 0 && _waiters.Count == 0)
            {
                _state = -1;
                return ValueTask.FromResult(new AsyncWriteGuard<T>(this));
            }

            waiter = new WriteWaiter();
            _waiters.Enqueue(waiter);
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
                waiter.SetException(new ObjectDisposedException(nameof(AsyncRwLock<>)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef() => ref _value;

    internal void ReleaseRead()
    {
        List<Waiter>? toWake = null;
        lock (_gate)
        {
            if (_state <= 0)
            {
                return;
            }

            _state--;
            if (_state == 0 && !_disposed)
            {
                toWake = CollectReadyWaitersLocked();
            }
        }

        CompleteWaiters(toWake);
    }

    internal void ReleaseWrite()
    {
        List<Waiter>? toWake = null;
        lock (_gate)
        {
            if (_state != -1)
            {
                return;
            }

            _state = 0;
            if (!_disposed)
            {
                toWake = CollectReadyWaitersLocked();
            }
        }

        CompleteWaiters(toWake);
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
                if (state is (AsyncRwLock<T> self, Waiter w))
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
        List<Waiter>? toWake = null;

        lock (_gate)
        {
            if (!waiter.Done)
            {
                waiter.Done = true;
                shouldCancel = true;
                if (!_disposed)
                {
                    toWake = CollectReadyWaitersLocked();
                }
            }
        }

        if (shouldCancel)
        {
            waiter.Registration.Dispose();
            waiter.SetException(new OperationCanceledException(ct));
        }

        CompleteWaiters(toWake);
    }

    private List<Waiter>? CollectReadyWaitersLocked()
    {
        List<Waiter>? granted = null;

        while (_waiters.Count > 0)
        {
            Waiter head = _waiters.Peek();
            if (head.Done)
            {
                _ = _waiters.Dequeue();
                continue;
            }

            if (head.IsWriter)
            {
                if (_state != 0)
                {
                    break;
                }

                _ = _waiters.Dequeue();
                head.Done = true;
                _state = -1;
                granted ??= [];
                granted.Add(head);
                break;
            }

            if (_state < 0)
            {
                break;
            }

            _ = _waiters.Dequeue();
            head.Done = true;
            _state++;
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
            waiter.Registration.Dispose();
            waiter.Grant(this);
        }
    }

    private abstract class Waiter(bool isWriter)
    {
        public bool IsWriter { get; } = isWriter;

        public bool Done { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public abstract void Grant(AsyncRwLock<T> owner);

        public abstract void SetException(Exception exception);
    }

    private sealed class ReadWaiter() : Waiter(isWriter: false), IValueTaskSource<AsyncReadGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncReadGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ValueTask<AsyncReadGuard<T>> AsValueTask() => new(this, _core.Version);

        public override void Grant(AsyncRwLock<T> owner) => _core.SetResult(new AsyncReadGuard<T>(owner));

        public override void SetException(Exception exception) => _core.SetException(exception);

        AsyncReadGuard<T> IValueTaskSource<AsyncReadGuard<T>>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<AsyncReadGuard<T>>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<AsyncReadGuard<T>>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class WriteWaiter() : Waiter(isWriter: true), IValueTaskSource<AsyncWriteGuard<T>>
    {
        private ManualResetValueTaskSourceCore<AsyncWriteGuard<T>> _core = new()
        {
            RunContinuationsAsynchronously = true,
        };

        public ValueTask<AsyncWriteGuard<T>> AsValueTask() => new(this, _core.Version);

        public override void Grant(AsyncRwLock<T> owner) => _core.SetResult(new AsyncWriteGuard<T>(owner));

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

/// <summary>Async shared read guard for <see cref="AsyncRwLock{T}"/>.</summary>
[MustUse("Dispose the AsyncReadGuard to release the read lock.")]
public struct AsyncReadGuard<T> : IDisposable
{
    private AsyncRwLock<T>? _lock;

    internal AsyncReadGuard(AsyncRwLock<T> rwLock)
    {
        _lock = rwLock;
    }

    /// <summary>Gets a read-only managed reference to the protected value.</summary>
    public readonly ref readonly T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_lock is null, nameof(AsyncReadGuard<>));
            return ref _lock.GetValueRef();
        }
    }

    /// <summary>Releases the shared read lock.</summary>
    public void Dispose()
    {
        AsyncRwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ReleaseRead();
        }
    }
}

/// <summary>Async exclusive write guard for <see cref="AsyncRwLock{T}"/>.</summary>
[MustUse("Dispose the AsyncWriteGuard to release the write lock.")]
public struct AsyncWriteGuard<T> : IDisposable
{
    private AsyncRwLock<T>? _lock;

    internal AsyncWriteGuard(AsyncRwLock<T> rwLock)
    {
        _lock = rwLock;
    }

    /// <summary>Gets a mutable managed reference to the protected value.</summary>
    public readonly ref T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_lock is null, nameof(AsyncWriteGuard<>));
            return ref _lock.GetValueRef();
        }
    }

    /// <summary>Releases the exclusive write lock.</summary>
    public void Dispose()
    {
        AsyncRwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ReleaseWrite();
        }
    }
}
