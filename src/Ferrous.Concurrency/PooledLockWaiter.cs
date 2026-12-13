using System.Threading.Tasks.Sources;

namespace Ferrous.Concurrency;

internal interface IPooledWaiter
{
    void ReturnToPool();
}

/// <summary>
/// Shared <see cref="ManualResetValueTaskSourceCore{TResult}"/> lifecycle state machine
/// used by pooled lock waiters (<see cref="AsyncMutex{T}"/> and <see cref="AsyncRwLock{T}"/>).
/// Guarantees <see cref="ManualResetValueTaskSourceCore{TResult}.Reset"/> never races with an
/// in-flight completion, an in-flight <c>OnCompleted</c> registration/dispatch, or an active cancellation callback.
/// </summary>
internal struct PooledWaiterState<TResult>
    where TResult : struct, IDisposable
{
    private const int StatePooled = 0;
    private const int StateRented = 1;
    private const int StateCompleting = 2;
    private const int StateCompleted = 3;
    private const int StateRetired = 4;

    private readonly Lock _gate;
    private ManualResetValueTaskSourceCore<TResult> _core;
    private int _state;
    private short _leaseToken;
    private bool _consumed;
    private bool _continuationRegistered;
    private bool _onCompletedInFlight;
    private bool _poolingDisabled;

    public PooledWaiterState()
    {
        _gate = new Lock();
    }

    public short Activate()
    {
        lock (_gate)
        {
            _core.RunContinuationsAsynchronously = true;
            _leaseToken = _core.Version;
            _consumed = false;
            _continuationRegistered = false;
            _onCompletedInFlight = false;
            _poolingDisabled = false;
            _state = StateRented;
            return _leaseToken;
        }
    }

    public void DisablePooling()
    {
        lock (_gate)
        {
            _poolingDisabled = true;
        }
    }

    public bool CompleteResult(TResult result, IPooledWaiter owner)
    {
        lock (_gate)
        {
            if (_state != StateRented)
            {
                return true;
            }

            _state = StateCompleting;
        }

        bool threw = false;
        try
        {
            _core.SetResult(result);
        }
        catch (Exception)
        {
            threw = true;
        }

        return FinishCompletion(owner, threw);
    }

    public void CompleteException(Exception exception, IPooledWaiter owner)
    {
        lock (_gate)
        {
            if (_state != StateRented)
            {
                return;
            }

            _state = StateCompleting;
        }

        bool threw = false;
        try
        {
            _core.SetException(exception);
        }
        catch (Exception)
        {
            threw = true;
        }

        _ = FinishCompletion(owner, threw);
    }

    public TResult GetResult(short token, IPooledWaiter owner)
    {
        bool shouldReturn = false;
        try
        {
            lock (_gate)
            {
                if (_state is StatePooled or StateRented or StateRetired
                    || _leaseToken != token
                    || _consumed
                    || _core.GetStatus(token) == ValueTaskSourceStatus.Pending)
                {
                    throw new InvalidOperationException(
                        "Cannot read result from lock waiter: token is invalid, operation is pending, or result was already consumed.");
                }

                _consumed = true;
                try
                {
                    return _core.GetResult(token);
                }
                finally
                {
                    if (_state == StateCompleted && !_onCompletedInFlight)
                    {
                        shouldReturn = FinalizeConsumedLocked();
                    }
                }
            }
        }
        finally
        {
            if (shouldReturn)
            {
                owner.ReturnToPool();
            }
        }
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        lock (_gate)
        {
            if (_state is StatePooled or StateRetired || _leaseToken != token || _consumed)
            {
                throw new InvalidOperationException(
                    "Cannot query status on lock waiter: token is invalid or result was already consumed.");
            }

            return _core.GetStatus(token);
        }
    }

    public void OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags,
        IPooledWaiter owner)
    {
        ArgumentNullException.ThrowIfNull(continuation);

        lock (_gate)
        {
            if (_state is StatePooled or StateRetired
                || _leaseToken != token
                || _consumed
                || _continuationRegistered)
            {
                throw new InvalidOperationException(
                    "Cannot attach continuation to lock waiter: token is invalid, continuation was already registered, or result was already consumed.");
            }

            _continuationRegistered = true;
            _onCompletedInFlight = true;
        }

        bool shouldReturn = false;
        try
        {
            _core.OnCompleted(continuation, state, token, flags);
        }
        catch (Exception)
        {
            HandleOnCompletedException(token);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _onCompletedInFlight = false;
                if (_consumed && _state == StateCompleted)
                {
                    shouldReturn = FinalizeConsumedLocked();
                }
            }

            if (shouldReturn)
            {
                owner.ReturnToPool();
            }
        }
    }

    private void HandleOnCompletedException(short token)
    {
        bool shouldDisposeOrphaned = false;
        TResult orphaned = default;

        lock (_gate)
        {
            if (_leaseToken == token && _state is not (StatePooled or StateRetired))
            {
                _poolingDisabled = true;
                if (!_consumed
                    && _state is StateCompleting or StateCompleted
                    && _core.GetStatus(token) == ValueTaskSourceStatus.Succeeded)
                {
                    _consumed = true;
                    orphaned = _core.GetResult(token);
                    if (_state == StateCompleted)
                    {
                        _state = StateRetired;
                    }

                    shouldDisposeOrphaned = true;
                }
                else if (_state == StateCompleted)
                {
                    _state = StateRetired;
                }
            }
        }

        if (shouldDisposeOrphaned)
        {
            orphaned.Dispose();
        }
    }

    private bool FinishCompletion(IPooledWaiter owner, bool threw)
    {
        bool shouldReturn = false;
        bool delivered;
        lock (_gate)
        {
            if (threw)
            {
                _poolingDisabled = true;
                delivered = _consumed;
                _state = StateRetired;
            }
            else if (_consumed && !_onCompletedInFlight)
            {
                delivered = true;
                shouldReturn = FinalizeConsumedLocked();
            }
            else
            {
                delivered = true;
                _state = StateCompleted;
            }
        }

        if (shouldReturn)
        {
            owner.ReturnToPool();
        }

        return delivered;
    }

    private bool FinalizeConsumedLocked()
    {
        if (!_poolingDisabled)
        {
            _core.Reset();
            _state = StatePooled;
            return true;
        }

        _state = StateRetired;
        return false;
    }
}
