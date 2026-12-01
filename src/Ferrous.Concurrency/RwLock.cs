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
    private bool _disposed;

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rw.EnterReadLock();
        return new ReadGuard<T>(this);
    }

    /// <summary>Attempts to acquire shared read access without blocking.</summary>
    [MustUse("Check whether TryRead succeeded and dispose the guard if acquired.")]
    public bool TryRead(out ReadGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        _rw.EnterWriteLock();
        return new WriteGuard<T>(this);
    }

    /// <summary>Attempts to acquire exclusive write access without blocking.</summary>
    [MustUse("Check whether TryWrite succeeded and dispose the guard if acquired.")]
    public bool TryWrite(out WriteGuard<T> guard)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        if (!_disposed)
        {
            _disposed = true;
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

/// <summary>
/// An async-capable data-owning reader-writer lock inspired by <c>tokio::sync::RwLock&lt;T&gt;</c>.
/// Compiled with .NET 11 runtime async (<c>runtime-async=on</c>) on <c>net11.0</c>.
/// </summary>
/// <typeparam name="T">The type of the protected value.</typeparam>
public sealed class AsyncRwLock<T> : IDisposable
{
    private readonly SemaphoreSlim _readerGate = new(1, 1);
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private int _activeReaders;
    private T _value;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="AsyncRwLock{T}"/> owning <paramref name="initialValue"/>.</summary>
    public AsyncRwLock(T initialValue)
    {
        _value = initialValue;
    }

    /// <summary>Asynchronously acquires shared read access.</summary>
    [MustUse("Await and dispose the AsyncReadGuard to release the read lock.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Concurrency", FerrousDiagnostics.LockHeldAcrossAwait, Justification = "Intentional two-semaphore AsyncRwLock reader-count synchronization.")]
    public async ValueTask<AsyncReadGuard<T>> ReadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _readerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (++_activeReaders == 1)
            {
                await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            _activeReaders--;
            throw;
        }
        finally
        {
            _readerGate.Release();
        }

        return new AsyncReadGuard<T>(this);
    }

    /// <summary>Asynchronously acquires exclusive write access.</summary>
    [MustUse("Await and dispose the AsyncWriteGuard to release the write lock.")]
    public async ValueTask<AsyncWriteGuard<T>> WriteAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new AsyncWriteGuard<T>(this);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _readerGate.Dispose();
            _writerGate.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValueRef() => ref _value;

    internal void ReleaseRead()
    {
        _readerGate.Wait(CancellationToken.None);
        try
        {
            if (--_activeReaders == 0)
            {
                _writerGate.Release();
            }
        }
        finally
        {
            _readerGate.Release();
        }
    }

    internal void ReleaseWrite() => _writerGate.Release();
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
