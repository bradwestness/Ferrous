using System.Runtime.CompilerServices;

namespace Ferrous.Concurrency;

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
