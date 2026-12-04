using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

/// <summary>
/// A reusable, version-token-checked <see cref="IValueTaskSource{TResult}"/> backed by
/// <see cref="ManualResetValueTaskSourceCore{TResult}"/> that automatically resets and returns
/// itself to its owning <see cref="ValueTaskSourcePool{T}"/> once awaited.
/// </summary>
/// <remarks>
/// <para>
/// Every producer completion method (<see cref="TrySetResult"/>, <see cref="TrySetException"/>,
/// <see cref="TrySetCanceled"/>) requires the <see cref="Token"/> captured when the source was rented.
/// Stale producers holding an old token cannot complete or corrupt a re-rented instance, and stale
/// double-awaits throw <see cref="InvalidOperationException"/> without double-returning the source
/// to the pool.
/// </para>
/// <para>
/// An internal four-state handoff ensures <see cref="ManualResetValueTaskSourceCore{TResult}.Reset"/>
/// is never invoked while a concurrent <see cref="ManualResetValueTaskSourceCore{TResult}.SetResult"/>
/// or <see cref="ManualResetValueTaskSourceCore{TResult}.SetException"/> call is still in flight.
/// </para>
/// </remarks>
/// <typeparam name="T">The result type produced by the <see cref="ValueTask{TResult}"/>.</typeparam>
public sealed class PooledValueTaskSource<T> : IValueTaskSource<T>
{
    private const int StatePooled = 0;
    private const int StateRented = 1;
    private const int StateCompleting = 2;
    private const int StateCompleted = 3;

    private readonly Lock _gate = new();
    private readonly ValueTaskSourcePool<T>? _pool;
    private ManualResetValueTaskSourceCore<T> _core;
    private int _state;
    private short _leaseToken;
    private bool _consumed;

    internal PooledValueTaskSource(ValueTaskSourcePool<T>? pool)
    {
        _pool = pool;
    }

    /// <summary>
    /// Gets the version token for the current rental lease. Pass this token to
    /// <see cref="TrySetResult"/>, <see cref="TrySetException"/>, or <see cref="TrySetCanceled"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the source is currently pooled (not rented).</exception>
    public short Token
    {
        get
        {
            lock (_gate)
            {
                if (_state == StatePooled || _consumed)
                {
                    throw new InvalidOperationException("Cannot read Token from a PooledValueTaskSource that is not currently rented.");
                }

                return _leaseToken;
            }
        }
    }

    /// <summary>
    /// Rents a <see cref="PooledValueTaskSource{T}"/> from the default bounded shared pool
    /// (<see cref="ValueTaskSourcePool{T}.Shared"/>).
    /// </summary>
    /// <param name="runContinuationsAsynchronously">
    /// Whether continuations should be forced to run asynchronously (defaults to <see langword="true"/>).
    /// </param>
    /// <returns>A freshly rented <see cref="PooledValueTaskSource{T}"/> ready for a single await.</returns>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Mirrors ArrayPool<T>.Shared / ValueTaskSource factory ergonomics; non-generic PooledValueTaskSource.Rent<T>() is also provided.")]
    public static PooledValueTaskSource<T> Rent(bool runContinuationsAsynchronously = true)
    {
        return ValueTaskSourcePool<T>.Shared.Rent(runContinuationsAsynchronously);
    }

    /// <summary>
    /// Creates a <see cref="ValueTask{TResult}"/> bound to this source's current rental lease.
    /// </summary>
    /// <returns>A <see cref="ValueTask{TResult}"/> that will complete when this source is signaled.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the source is currently pooled.</exception>
    [MustUse("Await the ValueTask so the PooledValueTaskSource is consumed and returned to its pool.")]
    public ValueTask<T> AsValueTask()
    {
        return new ValueTask<T>(this, Token);
    }

    /// <summary>
    /// Creates a <see cref="ValueTask{TResult}"/> bound to an explicit <paramref name="token"/>.
    /// </summary>
    /// <param name="token">The rental token obtained from <see cref="Token"/>.</param>
    /// <returns>A <see cref="ValueTask{TResult}"/> bound to <paramref name="token"/>.</returns>
    [MustUse("Await the ValueTask so the PooledValueTaskSource is consumed and returned to its pool.")]
    public ValueTask<T> AsValueTask(short token)
    {
        return new ValueTask<T>(this, token);
    }

    /// <summary>
    /// Attempts to complete this source with <paramref name="result"/> if <paramref name="token"/>
    /// still matches the active rental lease.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="result">The result value to deliver to the awaiter.</param>
    /// <returns>
    /// <see langword="true"/> if this call transitioned the source to the completed state;
    /// <see langword="false"/> if the token is stale or the source was already completed.
    /// </returns>
    public bool TrySetResult(short token, T result)
    {
        lock (_gate)
        {
            if (_state != StateRented || _leaseToken != token)
            {
                return false;
            }

            _state = StateCompleting;
        }

        try
        {
            _core.SetResult(result);
        }
        finally
        {
            FinishCompletion();
        }

        return true;
    }

    /// <summary>
    /// Completes this source with <paramref name="result"/>, throwing if <paramref name="token"/>
    /// is stale or the source was already completed.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="result">The result value to deliver to the awaiter.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <paramref name="token"/> is stale or the source was already completed.
    /// </exception>
    public void SetResult(short token, T result)
    {
        if (!TrySetResult(token, result))
        {
            throw new InvalidOperationException("Cannot complete PooledValueTaskSource: token is stale or source was already completed.");
        }
    }

    /// <summary>
    /// Attempts to fault this source with <paramref name="exception"/> if <paramref name="token"/>
    /// still matches the active rental lease.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="exception">The exception to propagate to the awaiter.</param>
    /// <returns>
    /// <see langword="true"/> if this call transitioned the source to the faulted state;
    /// <see langword="false"/> if the token is stale or the source was already completed.
    /// </returns>
    public bool TrySetException(short token, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        lock (_gate)
        {
            if (_state != StateRented || _leaseToken != token)
            {
                return false;
            }

            _state = StateCompleting;
        }

        try
        {
            _core.SetException(exception);
        }
        finally
        {
            FinishCompletion();
        }

        return true;
    }

    /// <summary>
    /// Faults this source with <paramref name="exception"/>, throwing if <paramref name="token"/>
    /// is stale or the source was already completed.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="exception">The exception to propagate to the awaiter.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <paramref name="token"/> is stale or the source was already completed.
    /// </exception>
    public void SetException(short token, Exception exception)
    {
        if (!TrySetException(token, exception))
        {
            throw new InvalidOperationException("Cannot fault PooledValueTaskSource: token is stale or source was already completed.");
        }
    }

    /// <summary>
    /// Attempts to cancel this source with an <see cref="OperationCanceledException"/> bound to
    /// <paramref name="cancellationToken"/> if <paramref name="token"/> still matches the active lease.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="cancellationToken">The cancellation token to associate with the cancellation exception.</param>
    /// <returns>
    /// <see langword="true"/> if this call transitioned the source to the canceled state;
    /// <see langword="false"/> if the token is stale or the source was already completed.
    /// </returns>
    public bool TrySetCanceled(short token, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state != StateRented || _leaseToken != token)
            {
                return false;
            }

            _state = StateCompleting;
        }

        try
        {
            _core.SetException(new OperationCanceledException(cancellationToken));
        }
        finally
        {
            FinishCompletion();
        }

        return true;
    }

    /// <summary>
    /// Cancels this source, throwing if <paramref name="token"/> is stale or the source was already completed.
    /// </summary>
    /// <param name="token">The rental token captured when this source was rented.</param>
    /// <param name="cancellationToken">The cancellation token to associate with the cancellation exception.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if <paramref name="token"/> is stale or the source was already completed.
    /// </exception>
    public void SetCanceled(short token, CancellationToken cancellationToken = default)
    {
        if (!TrySetCanceled(token, cancellationToken))
        {
            throw new InvalidOperationException("Cannot cancel PooledValueTaskSource: token is stale or source was already completed.");
        }
    }

    internal void Activate(bool runContinuationsAsynchronously)
    {
        lock (_gate)
        {
            _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
            _leaseToken = _core.Version;
            _consumed = false;
            _state = StateRented;
        }
    }

    T IValueTaskSource<T>.GetResult(short token)
    {
        bool shouldReturn = false;
        try
        {
            lock (_gate)
            {
                if (_state is StatePooled or StateRented
                    || _leaseToken != token
                    || _consumed
                    || _core.GetStatus(token) == ValueTaskSourceStatus.Pending)
                {
                    throw new InvalidOperationException("Cannot read result from PooledValueTaskSource: token is invalid, operation is pending, or result was already consumed.");
                }

                _consumed = true;
                try
                {
                    return _core.GetResult(token);
                }
                finally
                {
                    if (_state == StateCompleted)
                    {
                        _core.Reset();
                        _state = StatePooled;
                        shouldReturn = true;
                    }
                }
            }
        }
        finally
        {
            if (shouldReturn)
            {
                _pool?.Return(this);
            }
        }
    }

    ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token)
    {
        lock (_gate)
        {
            if (_state == StatePooled || _leaseToken != token || _consumed)
            {
                throw new InvalidOperationException("Cannot query status on PooledValueTaskSource: token is invalid or result was already consumed.");
            }

            return _core.GetStatus(token);
        }
    }

    void IValueTaskSource<T>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        lock (_gate)
        {
            if (_state == StatePooled || _leaseToken != token || _consumed)
            {
                throw new InvalidOperationException("Cannot attach continuation to PooledValueTaskSource: token is invalid or result was already consumed.");
            }
        }

        _core.OnCompleted(continuation, state, token, flags);
    }

    private void FinishCompletion()
    {
        bool shouldReturn = false;
        lock (_gate)
        {
            if (_consumed)
            {
                _core.Reset();
                _state = StatePooled;
                shouldReturn = true;
            }
            else
            {
                _state = StateCompleted;
            }
        }

        if (shouldReturn)
        {
            _pool?.Return(this);
        }
    }
}
