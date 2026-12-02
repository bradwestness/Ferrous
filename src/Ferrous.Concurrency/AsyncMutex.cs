using System.Runtime.CompilerServices;

namespace Ferrous.Concurrency;

/// <summary>
/// An async-capable data-owning mutual exclusion primitive inspired by <c>tokio::sync::Mutex&lt;T&gt;</c>.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncMutex<T> : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private T _value;
    private int _disposed;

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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!cancellationToken.IsCancellationRequested && _semaphore.Wait(0, CancellationToken.None))
        {
            return ValueTask.FromResult(new AsyncMutexGuard<T>(this));
        }

        return LockSlowAsync(cancellationToken);
    }

    private async ValueTask<AsyncMutexGuard<T>> LockSlowAsync(CancellationToken cancellationToken)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new AsyncMutexGuard<T>(this);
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_semaphore.Wait(0))
        {
            guard = new AsyncMutexGuard<T>(this);
            return true;
        }

        guard = default;
        return false;
    }

    /// <summary>
    /// Releases the underlying <see cref="SemaphoreSlim"/>.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _semaphore.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef() => ref _value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Release() => _semaphore.Release();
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
        var mutex = _mutex;
        if (mutex is not null)
        {
            _mutex = null;
            mutex.Release();
        }
    }
}
