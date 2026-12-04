using System.Runtime.CompilerServices;

namespace Ferrous.Concurrency;

/// <summary>
/// A data-owning mutual exclusion primitive inspired by Rust's <c>std::sync::Mutex&lt;T&gt;</c>.
/// The protected value can only be accessed while holding a stack-allocated <see cref="MutexGuard{T}"/>.
/// </summary>
/// <remarks>
/// Unlike <see cref="AsyncMutex{T}"/>, <see cref="AsyncRwLock{T}"/>, and <see cref="RwLock{T}"/>,
/// <see cref="Mutex{T}"/> intentionally does not implement <see cref="IDisposable"/> because it wraps
/// <see cref="Lock"/> (which holds no unmanaged resources or async waiter queue). This lets types hold
/// <c>private readonly Mutex&lt;T&gt;</c> fields without triggering disposable-field analyzers
/// (<c>FE0419</c>/<c>FE0434</c>/<c>CA2213</c>).
/// </remarks>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class Mutex<T>
{
    private readonly Lock _lock = new();
    private T _value;
    private ulong _nextToken;
    private ulong _holderToken;

    /// <summary>
    /// Initializes a new <see cref="Mutex{T}"/> owning <paramref name="initialValue"/>.
    /// </summary>
    /// <param name="initialValue">The initial protected value.</param>
    public Mutex(T initialValue)
    {
        _value = initialValue;
    }

    /// <summary>
    /// Acquires the mutex and returns a stack-allocated <see cref="MutexGuard{T}"/>
    /// providing exclusive access to the protected value.
    /// </summary>
    /// <returns>A <see cref="MutexGuard{T}"/> that releases the lock when disposed.</returns>
    [MustUse("Hold the MutexGuard in a 'using' declaration so the lock is released.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public MutexGuard<T> Lock()
    {
        if (_lock.IsHeldByCurrentThread)
        {
            throw new LockRecursionException("Mutex<T> does not support recursive acquisition.");
        }

        _lock.Enter();
        ulong token = ++_nextToken;
        Volatile.Write(ref _holderToken, token);
        return new MutexGuard<T>(this, token);
    }

    /// <summary>
    /// Attempts to acquire the mutex without blocking.
    /// </summary>
    /// <param name="guard">
    /// When this method returns <see langword="true"/>, contains the acquired <see cref="MutexGuard{T}"/>;
    /// otherwise, the default (unacquired) guard.
    /// </param>
    /// <returns><see langword="true"/> if the lock was acquired; otherwise, <see langword="false"/>.</returns>
    [MustUse("Check whether TryLock succeeded and dispose the guard if acquired.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryLock(out MutexGuard<T> guard)
    {
        if (!_lock.IsHeldByCurrentThread && _lock.TryEnter())
        {
            ulong token = ++_nextToken;
            Volatile.Write(ref _holderToken, token);
            guard = new MutexGuard<T>(this, token);
            return true;
        }

        guard = default;
        return false;
    }

    /// <summary>
    /// Acquires the lock, invokes <paramref name="action"/> with the protected value, and releases the lock.
    /// </summary>
    /// <param name="action">The callback to execute while holding the lock.</param>
    public void WithLock(Action<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var guard = Lock();
        action(guard.Value);
    }

    /// <summary>
    /// Acquires the lock, invokes <paramref name="func"/> with the protected value, releases the lock, and returns the result.
    /// </summary>
    /// <typeparam name="TResult">The return type of <paramref name="func"/>.</typeparam>
    /// <param name="func">The callback to execute while holding the lock.</param>
    /// <returns>The value returned by <paramref name="func"/>.</returns>
    public TResult WithLock<TResult>(Func<T, TResult> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        using var guard = Lock();
        return func(guard.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(!_lock.IsHeldByCurrentThread || Volatile.Read(ref _holderToken) != token, typeof(MutexGuard<T>));
        return ref _value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Exit(ulong token)
    {
        if (_lock.IsHeldByCurrentThread && Volatile.Read(ref _holderToken) == token)
        {
            Volatile.Write(ref _holderToken, 0);
            _lock.Exit();
        }
    }
}

/// <summary>
/// A stack-allocated RAII guard providing exclusive access to the value owned by a <see cref="Mutex{T}"/>.
/// Because this is a <see langword="ref struct"/>, it cannot escape to the heap or be held across <c>await</c>.
/// Carries a unique acquisition token so disposing a stale copy can never release another holder's lock.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
[MustUse("Dispose the MutexGuard (e.g., with 'using var guard = mutex.Lock();') to release the lock.")]
public ref struct MutexGuard<T>
{
    private Mutex<T>? _mutex;
    private readonly ulong _token;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal MutexGuard(Mutex<T> mutex, ulong token)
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
            Mutex<T>? mutex = _mutex;
            ObjectDisposedException.ThrowIf(mutex is null, typeof(MutexGuard<T>));
            return ref mutex.GetValueRef(_token);
        }
    }

    /// <summary>
    /// Releases the underlying <see cref="Mutex{T}"/> lock. Safe to call more than once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        var mutex = _mutex;
        if (mutex is not null)
        {
            _mutex = null;
            mutex.Exit(_token);
        }
    }
}
