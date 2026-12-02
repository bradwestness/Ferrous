using System.Runtime.CompilerServices;

namespace Ferrous.Concurrency;

/// <summary>
/// A data-owning reader-writer lock inspired by Rust's <c>std::sync::RwLock&lt;T&gt;</c>.
/// Multiple readers may hold <see cref="ReadGuard{T}"/> concurrently, while writers acquire
/// exclusive access via <see cref="WriteGuard{T}"/>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class RwLock<T> : IDisposable
{
    private readonly ReaderWriterLockSlim _rw = new(LockRecursionPolicy.NoRecursion);
    private T _value;
    private int _disposed;

    /// <summary>Initializes a new <see cref="RwLock{T}"/> owning <paramref name="initialValue"/>.</summary>
    public RwLock(T initialValue)
    {
        _value = initialValue;
    }

    /// <summary>Acquires shared read access and returns a stack-allocated <see cref="ReadGuard{T}"/>.</summary>
    [MustUse("Hold the ReadGuard in a 'using' declaration so the read lock is released.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadGuard<T> Read()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _rw.EnterReadLock();
        return new ReadGuard<T>(this);
    }

    /// <summary>Attempts to acquire shared read access without blocking.</summary>
    [MustUse("Check whether TryRead succeeded and dispose the guard if acquired.")]
    public bool TryRead(out ReadGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_rw.TryEnterReadLock(0))
        {
            guard = new ReadGuard<T>(this);
            return true;
        }

        guard = default;
        return false;
    }

    /// <summary>Acquires exclusive write access and returns a stack-allocated <see cref="WriteGuard{T}"/>.</summary>
    [MustUse("Hold the WriteGuard in a 'using' declaration so the write lock is released.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public WriteGuard<T> Write()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _rw.EnterWriteLock();
        return new WriteGuard<T>(this);
    }

    /// <summary>Attempts to acquire exclusive write access without blocking.</summary>
    [MustUse("Check whether TryWrite succeeded and dispose the guard if acquired.")]
    public bool TryWrite(out WriteGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_rw.TryEnterWriteLock(0))
        {
            guard = new WriteGuard<T>(this);
            return true;
        }

        guard = default;
        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _rw.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef() => ref _value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitRead() => _rw.ExitReadLock();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitWrite() => _rw.ExitWriteLock();
}

/// <summary>Stack-allocated shared read guard for <see cref="RwLock{T}"/>.</summary>
[MustUse("Dispose the ReadGuard to release the read lock.")]
public ref struct ReadGuard<T>
{
    private RwLock<T>? _lock;

    internal ReadGuard(RwLock<T> rwLock)
    {
        _lock = rwLock;
    }

    /// <summary>Gets a read-only managed reference to the protected value.</summary>
    public readonly ref readonly T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_lock is null, nameof(ReadGuard<>));
            return ref _lock.GetValueRef();
        }
    }

    /// <summary>Releases the shared read lock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        RwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ExitRead();
        }
    }
}

/// <summary>Stack-allocated exclusive write guard for <see cref="RwLock{T}"/>.</summary>
[MustUse("Dispose the WriteGuard to release the write lock.")]
public ref struct WriteGuard<T>
{
    private RwLock<T>? _lock;

    internal WriteGuard(RwLock<T> rwLock)
    {
        _lock = rwLock;
    }

    /// <summary>Gets a mutable managed reference to the protected value.</summary>
    public readonly ref T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_lock is null, nameof(WriteGuard<>));
            return ref _lock.GetValueRef();
        }
    }

    /// <summary>Releases the exclusive write lock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        RwLock<T>? rw = _lock;
        if (rw is not null)
        {
            _lock = null;
            rw.ExitWrite();
        }
    }
}
