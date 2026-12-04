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
    private readonly Lock _tokenGate = new();
    private T _value;
    private ulong _nextToken;
    private ulong _writeToken;
    private ulong _singleReaderToken;
    private HashSet<ulong>? _activeReaderTokens;
    private int _activeReaders;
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
        return new ReadGuard<T>(this, TrackReadAcquire());
    }

    /// <summary>Attempts to acquire shared read access without blocking.</summary>
    [MustUse("Check whether TryRead succeeded and dispose the guard if acquired.")]
    public bool TryRead(out ReadGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_rw.IsReadLockHeld && !_rw.IsWriteLockHeld && _rw.TryEnterReadLock(0))
        {
            guard = new ReadGuard<T>(this, TrackReadAcquire());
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
        ulong token = Interlocked.Increment(ref _nextToken);
        Volatile.Write(ref _writeToken, token);
        return new WriteGuard<T>(this, token);
    }

    /// <summary>Attempts to acquire exclusive write access without blocking.</summary>
    [MustUse("Check whether TryWrite succeeded and dispose the guard if acquired.")]
    public bool TryWrite(out WriteGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_rw.IsReadLockHeld && !_rw.IsWriteLockHeld && _rw.TryEnterWriteLock(0))
        {
            ulong token = Interlocked.Increment(ref _nextToken);
            Volatile.Write(ref _writeToken, token);
            guard = new WriteGuard<T>(this, token);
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
            try
            {
                _rw.Dispose();
            }
            catch (SynchronizationLockException)
            {
                Volatile.Write(ref _disposed, 0);
                throw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly T GetReadValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(!_rw.IsReadLockHeld || !IsReadTokenActive(token), typeof(ReadGuard<T>));
        return ref _value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetWriteValueRef(ulong token)
    {
        ObjectDisposedException.ThrowIf(!_rw.IsWriteLockHeld || Volatile.Read(ref _writeToken) != token, typeof(WriteGuard<T>));
        return ref _value;
    }

    internal void ExitRead(ulong token)
    {
        if (!_rw.IsReadLockHeld || !TryReleaseReadToken(token))
        {
            return;
        }

        _rw.ExitReadLock();
    }

    internal void ExitWrite(ulong token)
    {
        if (_rw.IsWriteLockHeld && Volatile.Read(ref _writeToken) == token)
        {
            Volatile.Write(ref _writeToken, 0);
            _rw.ExitWriteLock();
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

        lock (_tokenGate)
        {
            return _activeReaders > 0
                && (_singleReaderToken == token
                    || (_activeReaderTokens is not null && _activeReaderTokens.Contains(token)));
        }
    }

    private ulong TrackReadAcquire()
    {
        ulong token = Interlocked.Increment(ref _nextToken);
        lock (_tokenGate)
        {
            if (_activeReaders == 0)
            {
                _activeReaders = 1;
                _singleReaderToken = token;
                return token;
            }

            _activeReaderTokens ??= [];
            if (_singleReaderToken != 0)
            {
                _ = _activeReaderTokens.Add(_singleReaderToken);
                _singleReaderToken = 0;
            }

            _ = _activeReaderTokens.Add(token);
            _activeReaders++;
            return token;
        }
    }

    private bool TryReleaseReadToken(ulong token)
    {
        if (token == 0)
        {
            return false;
        }

        lock (_tokenGate)
        {
            if (_activeReaders <= 0)
            {
                return false;
            }

            if (_singleReaderToken == token)
            {
                _singleReaderToken = 0;
                _activeReaders--;
                return true;
            }

            if (_activeReaderTokens is not null && _activeReaderTokens.Remove(token))
            {
                _activeReaders--;
                return true;
            }

            return false;
        }
    }
}

/// <summary>
/// Stack-allocated shared read guard for <see cref="RwLock{T}"/>.
/// Carries a unique acquisition token so disposing a stale copy can never release another read lock.
/// </summary>
[MustUse("Dispose the ReadGuard to release the read lock.")]
public ref struct ReadGuard<T>
{
    private RwLock<T>? _lock;
    private readonly ulong _token;

    internal ReadGuard(RwLock<T> rwLock, ulong token)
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
            RwLock<T>? rw = _lock;
            ObjectDisposedException.ThrowIf(rw is null, typeof(ReadGuard<T>));
            return ref rw.GetReadValueRef(_token);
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
            rw.ExitRead(_token);
        }
    }
}

/// <summary>
/// Stack-allocated exclusive write guard for <see cref="RwLock{T}"/>.
/// Carries a unique acquisition token so disposing a stale copy can never release another write lock.
/// </summary>
[MustUse("Dispose the WriteGuard to release the write lock.")]
public ref struct WriteGuard<T>
{
    private RwLock<T>? _lock;
    private readonly ulong _token;

    internal WriteGuard(RwLock<T> rwLock, ulong token)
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
            RwLock<T>? rw = _lock;
            ObjectDisposedException.ThrowIf(rw is null, typeof(WriteGuard<T>));
            return ref rw.GetWriteValueRef(_token);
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
            rw.ExitWrite(_token);
        }
    }
}
