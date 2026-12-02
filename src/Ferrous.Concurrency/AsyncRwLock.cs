using System.Runtime.CompilerServices;

namespace Ferrous.Concurrency;

/// <summary>
/// A writer-fair, async-capable data-owning reader-writer lock inspired by <c>tokio::sync::RwLock&lt;T&gt;</c>.
/// Uses a zero-allocation fast path when uncontended, never blocks ThreadPool threads on release,
/// and prevents writer starvation via a FIFO waiter queue.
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

        Waiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state >= 0 && _waiters.Count == 0)
            {
                _state++;
                return ValueTask.FromResult(new AsyncReadGuard<T>(this));
            }

            waiter = new Waiter(isWriter: false);
            _waiters.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return AwaitReadAsync(waiter);
    }

    /// <summary>Asynchronously acquires exclusive write access.</summary>
    [MustUse("Await and dispose the AsyncWriteGuard to release the write lock.")]
    public ValueTask<AsyncWriteGuard<T>> WriteAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<AsyncWriteGuard<T>>(cancellationToken);
        }

        Waiter waiter;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state == 0 && _waiters.Count == 0)
            {
                _state = -1;
                return ValueTask.FromResult(new AsyncWriteGuard<T>(this));
            }

            waiter = new Waiter(isWriter: true);
            _waiters.Enqueue(waiter);
        }

        RegisterCancellation(waiter, cancellationToken);
        return AwaitWriteAsync(waiter);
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
                waiter.Tcs.TrySetException(new ObjectDisposedException(nameof(AsyncRwLock<>)));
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
            _state--;
            if (_state == 0)
            {
                toWake = CollectReadyWaitersLocked();
            }
        }

        CompleteWaiters(toWake);
    }

    internal void ReleaseWrite()
    {
        List<Waiter>? toWake;
        lock (_gate)
        {
            _state = 0;
            toWake = CollectReadyWaitersLocked();
        }

        CompleteWaiters(toWake);
    }

    private async ValueTask<AsyncReadGuard<T>> AwaitReadAsync(Waiter waiter)
    {
        await waiter.Tcs.Task.ConfigureAwait(false);
        return new AsyncReadGuard<T>(this);
    }

    private async ValueTask<AsyncWriteGuard<T>> AwaitWriteAsync(Waiter waiter)
    {
        await waiter.Tcs.Task.ConfigureAwait(false);
        return new AsyncWriteGuard<T>(this);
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
                toWake = CollectReadyWaitersLocked();
            }
        }

        if (shouldCancel)
        {
            waiter.Registration.Dispose();
            waiter.Tcs.TrySetCanceled(ct);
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

    private static void CompleteWaiters(List<Waiter>? waiters)
    {
        if (waiters is null)
        {
            return;
        }

        foreach (Waiter waiter in waiters)
        {
            waiter.Registration.Dispose();
            waiter.Tcs.TrySetResult();
        }
    }

    private sealed class Waiter(bool isWriter)
    {
        public bool IsWriter { get; } = isWriter;

        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Done { get; set; }

        public CancellationTokenRegistration Registration { get; set; }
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
