using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

internal abstract class AsyncRwLockWaiter<T>(AsyncRwLock<T> owner, bool isWriter) : IWaiterQueueNode<AsyncRwLockWaiter<T>>
{
    public AsyncRwLock<T> Owner { get; } = owner;

    public bool IsWriter { get; } = isWriter;

    public AsyncRwLockWaiter<T>? Prev { get; set; }

    public AsyncRwLockWaiter<T>? Next { get; set; }

    public AsyncRwLockWaiter<T>? NextWake { get; set; }

    public bool InQueue { get; set; }

    public bool Done { get; set; }

    public ulong GrantedToken { get; set; }

    public bool HasRegistration { get; set; }

    public CancellationTokenRegistration Registration { get; set; }

    public bool PendingHasRegistration { get; set; }

    public CancellationTokenRegistration PendingRegistration { get; set; }

    public void ResetFields()
    {
        Done = false;
        GrantedToken = 0;
        HasRegistration = false;
        Registration = default;
        PendingHasRegistration = false;
        PendingRegistration = default;
        NextWake = null;
    }

    public void PrepareForWake(ref AsyncRwLockWaiter<T>? wakeHead, ref AsyncRwLockWaiter<T>? wakeTail)
    {
        Done = true;
        PendingRegistration = Registration;
        PendingHasRegistration = HasRegistration;
        Registration = default;
        HasRegistration = false;
        NextWake = null;

        if (wakeTail is not null)
        {
            wakeTail.NextWake = this;
        }
        else
        {
            wakeHead = this;
        }

        wakeTail = this;
    }

    public static AsyncRwLockWaiter<T> AppendWakeList(AsyncRwLockWaiter<T>? first, AsyncRwLockWaiter<T> second)
    {
        if (first is null)
        {
            return second;
        }

        AsyncRwLockWaiter<T> tail = first;
        while (tail.NextWake is not null)
        {
            tail = tail.NextWake;
        }

        tail.NextWake = second;
        return first;
    }

    public abstract void DisablePooling();

    public abstract bool Grant(AsyncRwLock<T> owner, ulong token);

    public abstract void CompleteException(Exception exception);
}

internal sealed class AsyncRwReadWaiter<T>(AsyncRwLock<T> owner)
    : AsyncRwLockWaiter<T>(owner, isWriter: false),
      IValueTaskSource<AsyncReadGuard<T>>,
      IPooledWaiter,
      IPooledWaiterNode<AsyncRwReadWaiter<T>>
{
    private PooledWaiterState<AsyncReadGuard<T>> _vts = new();

    public AsyncRwReadWaiter<T>? PoolNext { get; set; }

    public short Activate() => _vts.Activate();

    public override void DisablePooling() => _vts.DisablePooling();

    public ValueTask<AsyncReadGuard<T>> AsValueTask(short token) => new(this, token);

    public override bool Grant(AsyncRwLock<T> owner, ulong token) => _vts.CompleteResult(new AsyncReadGuard<T>(owner, token), this);

    public override void CompleteException(Exception exception) => _vts.CompleteException(exception, this);

    void IPooledWaiter.ReturnToPool() => Owner.ReturnReadWaiter(this);

    AsyncReadGuard<T> IValueTaskSource<AsyncReadGuard<T>>.GetResult(short token) => _vts.GetResult(token, this);

    ValueTaskSourceStatus IValueTaskSource<AsyncReadGuard<T>>.GetStatus(short token) => _vts.GetStatus(token);

    void IValueTaskSource<AsyncReadGuard<T>>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags) => _vts.OnCompleted(continuation, state, token, flags, this);
}

internal sealed class AsyncRwWriteWaiter<T>(AsyncRwLock<T> owner)
    : AsyncRwLockWaiter<T>(owner, isWriter: true),
      IValueTaskSource<AsyncWriteGuard<T>>,
      IPooledWaiter,
      IPooledWaiterNode<AsyncRwWriteWaiter<T>>
{
    private PooledWaiterState<AsyncWriteGuard<T>> _vts = new();

    public AsyncRwWriteWaiter<T>? PoolNext { get; set; }

    public short Activate() => _vts.Activate();

    public override void DisablePooling() => _vts.DisablePooling();

    public ValueTask<AsyncWriteGuard<T>> AsValueTask(short token) => new(this, token);

    public override bool Grant(AsyncRwLock<T> owner, ulong token) => _vts.CompleteResult(new AsyncWriteGuard<T>(owner, token), this);

    public override void CompleteException(Exception exception) => _vts.CompleteException(exception, this);

    void IPooledWaiter.ReturnToPool() => Owner.ReturnWriteWaiter(this);

    AsyncWriteGuard<T> IValueTaskSource<AsyncWriteGuard<T>>.GetResult(short token) => _vts.GetResult(token, this);

    ValueTaskSourceStatus IValueTaskSource<AsyncWriteGuard<T>>.GetStatus(short token) => _vts.GetStatus(token);

    void IValueTaskSource<AsyncWriteGuard<T>>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags) => _vts.OnCompleted(continuation, state, token, flags, this);
}
