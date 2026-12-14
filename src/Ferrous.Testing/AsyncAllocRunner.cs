using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Testing;

internal sealed class TaskAllocRunner
{
    private readonly Func<Task> _action;
    private readonly int _iterations;
    private readonly long _maxBytes;
    private readonly double _maxBytesPerOp;
    private readonly bool _isPerOp;
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _continueAction;
    private int _remaining;
    private int _startThreadId;
    private long _beforeTotal;
    private long _beforeThread;
    private bool _inOnCompleted;
    private bool _everLeftThread;
    private ConfiguredTaskAwaitable.ConfiguredTaskAwaiter _awaiter;

    public TaskAllocRunner(Func<Task> action, int iterations, long maxBytes, double maxBytesPerOp, bool isPerOp)
    {
        _action = action;
        _iterations = iterations;
        _maxBytes = maxBytes;
        _maxBytesPerOp = maxBytesPerOp;
        _isPerOp = isPerOp;
        _remaining = iterations;
        _continueAction = ContinueAfterAwait;
    }

    public Task Task => _tcs.Task;

    public void Start()
    {
        _startThreadId = Environment.CurrentManagedThreadId;
        _beforeThread = GC.GetAllocatedBytesForCurrentThread();
        _beforeTotal = GC.GetTotalAllocatedBytes(precise: true);
        DriveLoop();
    }

    private void DriveLoop()
    {
        try
        {
            while (_remaining > 0)
            {
                _remaining--;
                ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter = _action().ConfigureAwait(false).GetAwaiter();
                if (!awaiter.IsCompleted)
                {
                    _awaiter = awaiter;
                    bool onStartThread = Environment.CurrentManagedThreadId == _startThreadId;
                    if (onStartThread)
                    {
                        _inOnCompleted = true;
                    }

                    try
                    {
                        awaiter.UnsafeOnCompleted(_continueAction);
                    }
                    finally
                    {
                        if (onStartThread)
                        {
                            _inOnCompleted = false;
                        }
                    }

                    return;
                }

                awaiter.GetResult();
            }

            Finish();
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }

    private void ContinueAfterAwait()
    {
        try
        {
            if (Environment.CurrentManagedThreadId != _startThreadId || !_inOnCompleted)
            {
                _everLeftThread = true;
            }
            else
            {
                _inOnCompleted = false;
            }

            _awaiter.GetResult();
            _awaiter = default;
            DriveLoop();
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }

    private void Finish()
    {
        long allocated = (_everLeftThread || Environment.CurrentManagedThreadId != _startThreadId)
            ? GC.GetTotalAllocatedBytes(precise: true) - _beforeTotal
            : GC.GetAllocatedBytesForCurrentThread() - _beforeThread;
        if (_isPerOp)
        {
            AllocAssert.ThrowIfOverPerOpBudget(allocated, _iterations, _maxBytesPerOp);
        }
        else if (allocated > _maxBytes)
        {
            throw new FerrousAssertionException(
                $"Expected at most {_maxBytes} allocated bytes across async execution, but allocated {allocated} bytes.");
        }

        _tcs.TrySetResult();
    }
}

internal sealed class ValueTaskAllocRunner
{
    static ValueTaskAllocRunner()
    {
        // Prime BCL ValueTask / ValueTaskAwaiter and ManualResetValueTaskSourceCoreShared static fields
        // (e.g., s_canceledTask, s_invokeActionDelegate, and s_sentinel) once before any measurement.
        var primer = new PrimingValueTaskSource();
        ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter =
            new ValueTask(primer, primer.Version).ConfigureAwait(false).GetAwaiter();
        _ = awaiter.IsCompleted;
        awaiter.UnsafeOnCompleted(static () => { });
        awaiter.GetResult();
    }

    private readonly Func<ValueTask> _action;
    private readonly int _iterations;
    private readonly long _maxBytes;
    private readonly double _maxBytesPerOp;
    private readonly bool _isPerOp;
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action _continueAction;
    private int _remaining;
    private int _startThreadId;
    private long _beforeTotal;
    private long _beforeThread;
    private bool _inOnCompleted;
    private bool _everLeftThread;
    private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _awaiter;

    public ValueTaskAllocRunner(Func<ValueTask> action, int iterations, long maxBytes, double maxBytesPerOp, bool isPerOp)
    {
        _action = action;
        _iterations = iterations;
        _maxBytes = maxBytes;
        _maxBytesPerOp = maxBytesPerOp;
        _isPerOp = isPerOp;
        _remaining = iterations;
        _continueAction = ContinueAfterAwait;
    }

    public Task Task => _tcs.Task;

    public void Start()
    {
        _startThreadId = Environment.CurrentManagedThreadId;
        _beforeThread = GC.GetAllocatedBytesForCurrentThread();
        _beforeTotal = GC.GetTotalAllocatedBytes(precise: true);
        DriveLoop();
    }

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "Zero-allocation continuation runner drives each ValueTask awaiter once without async state-machine or runtime-async continuation allocation.")]
    private void DriveLoop()
    {
        try
        {
            while (_remaining > 0)
            {
                _remaining--;
                ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter = _action().ConfigureAwait(false).GetAwaiter();
                if (!awaiter.IsCompleted)
                {
                    _awaiter = awaiter;
                    bool onStartThread = Environment.CurrentManagedThreadId == _startThreadId;
                    if (onStartThread)
                    {
                        _inOnCompleted = true;
                    }

                    try
                    {
                        awaiter.UnsafeOnCompleted(_continueAction);
                    }
                    finally
                    {
                        if (onStartThread)
                        {
                            _inOnCompleted = false;
                        }
                    }

                    return;
                }

                awaiter.GetResult();
            }

            Finish();
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }

    private void ContinueAfterAwait()
    {
        try
        {
            if (Environment.CurrentManagedThreadId != _startThreadId || !_inOnCompleted)
            {
                _everLeftThread = true;
            }
            else
            {
                _inOnCompleted = false;
            }

            _awaiter.GetResult();
            _awaiter = default;
            DriveLoop();
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }

    private void Finish()
    {
        long allocated = (_everLeftThread || Environment.CurrentManagedThreadId != _startThreadId)
            ? GC.GetTotalAllocatedBytes(precise: true) - _beforeTotal
            : GC.GetAllocatedBytesForCurrentThread() - _beforeThread;
        if (_isPerOp)
        {
            AllocAssert.ThrowIfOverPerOpBudget(allocated, _iterations, _maxBytesPerOp);
        }
        else if (allocated > _maxBytes)
        {
            throw new FerrousAssertionException(
                $"Expected at most {_maxBytes} allocated bytes across async execution, but allocated {allocated} bytes.");
        }

        _tcs.TrySetResult();
    }
}

internal sealed class PrimingValueTaskSource : IValueTaskSource
{
    private ManualResetValueTaskSourceCore<bool> _core;

    public short Version => _core.Version;

    public void GetResult(short token) => _ = _core.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
        _core.SetResult(true);
    }
}

internal readonly struct PreBoxAwaitable : ICriticalNotifyCompletion
{
    public PreBoxAwaitable GetAwaiter() => this;

    public bool IsCompleted => false;

    public void GetResult()
    {
    }

    public void OnCompleted(Action continuation) => continuation();

    public void UnsafeOnCompleted(Action continuation) => continuation();
}
