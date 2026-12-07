using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Ferrous.Testing;

/// <summary>
/// Runtime zero-allocation, per-operation budget, async allocation, and GC-free assertions backed by
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/>, <see cref="GC.GetTotalAllocatedBytes(bool)"/>,
/// and <see cref="GC.CollectionCount(int)"/>.
/// Acts as a unit-test companion to compile-time <c>[NoAlloc]</c> enforcement.
/// </summary>
public static class AllocAssert
{
    /// <summary>
    /// Asserts that <paramref name="action"/> allocates zero managed bytes on the current thread
    /// after running <paramref name="warmupIterations"/> warmup calls.
    /// </summary>
    /// <param name="action">The delegate to measure.</param>
    /// <param name="warmupIterations">Number of warmup invocations to JIT and prime caches before measuring.</param>
    public static void Zero(Action action, int warmupIterations = 1)
    {
        AtMost(action, maxBytes: 0, warmupIterations);
    }

    /// <summary>
    /// Asserts that <paramref name="func"/> allocates zero managed bytes on the current thread
    /// after running <paramref name="warmupIterations"/> warmup calls, and returns its result.
    /// </summary>
    /// <typeparam name="T">The return type of the delegate.</typeparam>
    /// <param name="func">The delegate to measure.</param>
    /// <param name="warmupIterations">Number of warmup invocations to JIT and prime caches before measuring.</param>
    /// <returns>The value returned by the measured invocation.</returns>
    public static T Zero<T>(Func<T> func, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(func);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            _ = func();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        T result = func();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (allocated > 0)
        {
            throw new FerrousAssertionException(
                $"Expected 0 allocated bytes, but allocated {allocated} bytes on the current thread.");
        }

        return result;
    }

    /// <summary>
    /// Asserts that <paramref name="action"/> allocates at most <paramref name="maxBytes"/> managed bytes
    /// on the current thread after running <paramref name="warmupIterations"/> warmup calls.
    /// </summary>
    /// <param name="action">The delegate to measure.</param>
    /// <param name="maxBytes">The maximum permitted allocation in bytes.</param>
    /// <param name="warmupIterations">Number of warmup invocations to JIT and prime caches before measuring.</param>
    public static void AtMost(Action action, long maxBytes, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            action();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (allocated > maxBytes)
        {
            throw new FerrousAssertionException(
                $"Expected at most {maxBytes} allocated bytes, but allocated {allocated} bytes on the current thread.");
        }
    }

    /// <summary>
    /// Asserts that an asynchronous <see cref="Task"/> workload allocates zero managed bytes
    /// process-wide via <see cref="GC.GetTotalAllocatedBytes(bool)"/> after warmup.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static Task ZeroAsync(Func<Task> action, int warmupIterations = 1)
    {
        return AtMostAsync(action, maxBytes: 0, warmupIterations);
    }

    /// <summary>
    /// Asserts that an asynchronous <see cref="ValueTask"/> workload allocates zero managed bytes
    /// process-wide via <see cref="GC.GetTotalAllocatedBytes(bool)"/> after warmup.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    [OverloadResolutionPriority(1)]
    public static Task ZeroAsync(Func<ValueTask> action, int warmupIterations = 1)
    {
        return AtMostAsync(action, maxBytes: 0, warmupIterations);
    }

    /// <summary>
    /// Asserts that an asynchronous <see cref="Task"/> workload allocates at most <paramref name="maxBytes"/>
    /// managed bytes process-wide via <see cref="GC.GetTotalAllocatedBytes(bool)"/> after warmup.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="maxBytes">The maximum permitted allocation in bytes.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static async Task AtMostAsync(Func<Task> action, long maxBytes, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        var runner = new TaskAllocRunner(action, iterations: 1, maxBytes, maxBytesPerOp: 0, isPerOp: false);
        runner.Start();
        await runner.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts that an asynchronous <see cref="ValueTask"/> workload allocates at most <paramref name="maxBytes"/>
    /// managed bytes process-wide via <see cref="GC.GetTotalAllocatedBytes(bool)"/> after warmup.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="maxBytes">The maximum permitted allocation in bytes.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    [OverloadResolutionPriority(1)]
    public static async Task AtMostAsync(Func<ValueTask> action, long maxBytes, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        var runner = new ValueTaskAllocRunner(action, iterations: 1, maxBytes, maxBytesPerOp: 0, isPerOp: false);
        runner.Start();
        await runner.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts that <paramref name="iterations"/> consecutive runs of <paramref name="action"/> allocate
    /// at most <paramref name="maxBytesPerOp"/> bytes per operation on average on the current thread.
    /// </summary>
    /// <param name="action">The delegate to measure.</param>
    /// <param name="iterations">The number of measured iterations (must be positive).</param>
    /// <param name="maxBytesPerOp">Maximum allowed average bytes per operation.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static void PerOperation(Action action, int iterations, double maxBytesPerOp, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ValidatePerOperationArgs(iterations, maxBytesPerOp, warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            action();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            action();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        ThrowIfOverPerOpBudget(allocated, iterations, maxBytesPerOp);
    }

    /// <summary>
    /// Asserts that <paramref name="iterations"/> consecutive runs of an asynchronous <see cref="Task"/>
    /// workload allocate at most <paramref name="maxBytesPerOp"/> bytes per operation on average.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="iterations">The number of measured iterations (must be positive).</param>
    /// <param name="maxBytesPerOp">Maximum allowed average bytes per operation.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static async Task PerOperationAsync(Func<Task> action, int iterations, double maxBytesPerOp, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ValidatePerOperationArgs(iterations, maxBytesPerOp, warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        var runner = new TaskAllocRunner(action, iterations, maxBytes: 0, maxBytesPerOp, isPerOp: true);
        runner.Start();
        await runner.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts that <paramref name="iterations"/> consecutive runs of an asynchronous <see cref="ValueTask"/>
    /// workload allocate at most <paramref name="maxBytesPerOp"/> bytes per operation on average.
    /// Run async allocation-budget tests in a non-parallel test collection to avoid noise from concurrent tests.
    /// </summary>
    /// <param name="action">The asynchronous delegate to measure.</param>
    /// <param name="iterations">The number of measured iterations (must be positive).</param>
    /// <param name="maxBytesPerOp">Maximum allowed average bytes per operation.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    [OverloadResolutionPriority(1)]
    public static async Task PerOperationAsync(Func<ValueTask> action, int iterations, double maxBytesPerOp, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ValidatePerOperationArgs(iterations, maxBytesPerOp, warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        var runner = new ValueTaskAllocRunner(action, iterations, maxBytes: 0, maxBytesPerOp, isPerOp: true);
        runner.Start();
        await runner.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Asserts that executing <paramref name="action"/> after warmup triggers zero garbage collections
    /// across Gen0, Gen1, and Gen2 (process-wide; run in a non-parallel test collection).
    /// </summary>
    /// <param name="action">The delegate to execute.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static void NoGc(Action action, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            action();
        }

        GcSnapshot before = CaptureGcCounts();
        action();
        ThrowIfGcOccurred(before, CaptureGcCounts());
    }

    /// <summary>
    /// Asserts that executing an asynchronous <see cref="Task"/> workload after warmup triggers zero
    /// garbage collections across Gen0, Gen1, and Gen2 (process-wide; run in a non-parallel test collection).
    /// </summary>
    /// <param name="action">The asynchronous delegate to execute.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    public static async Task NoGcAsync(Func<Task> action, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        await default(PreBoxAwaitable);

        GcSnapshot before = CaptureGcCounts();
        await action().ConfigureAwait(false);
        ThrowIfGcOccurred(before, CaptureGcCounts());
    }

    /// <summary>
    /// Asserts that executing an asynchronous <see cref="ValueTask"/> workload after warmup triggers zero
    /// garbage collections across Gen0, Gen1, and Gen2 (process-wide; run in a non-parallel test collection).
    /// </summary>
    /// <param name="action">The asynchronous delegate to execute.</param>
    /// <param name="warmupIterations">Number of warmup invocations before measuring.</param>
    [OverloadResolutionPriority(1)]
    public static async Task NoGcAsync(Func<ValueTask> action, int warmupIterations = 1)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);

        for (int i = 0; i < warmupIterations; i++)
        {
            await action().ConfigureAwait(false);
        }

        await default(PreBoxAwaitable);

        GcSnapshot before = CaptureGcCounts();
        await action().ConfigureAwait(false);
        ThrowIfGcOccurred(before, CaptureGcCounts());
    }

    private static void ValidatePerOperationArgs(int iterations, double maxBytesPerOp, int warmupIterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(iterations, 0);
        if (!double.IsFinite(maxBytesPerOp) || maxBytesPerOp < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytesPerOp), "Maximum bytes per operation must be a finite non-negative number.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(warmupIterations);
    }

    private static void ThrowIfOverPerOpBudget(long allocated, int iterations, double maxBytesPerOp)
    {
        double actualPerOp = (double)allocated / iterations;
        if (actualPerOp > maxBytesPerOp)
        {
            string actualText = actualPerOp.ToString("F2", CultureInfo.InvariantCulture);
            string budgetText = maxBytesPerOp.ToString("F2", CultureInfo.InvariantCulture);
            throw new FerrousAssertionException(
                $"Expected at most {budgetText} bytes/op across {iterations} iterations, but allocated {allocated} bytes ({actualText} bytes/op).");
        }
    }

    private static GcSnapshot CaptureGcCounts()
    {
        // Read Gen2 -> Gen1 -> Gen0 and retry briefly if Gen0 changed mid-snapshot so the triple is consistent.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int gen0Before = GC.CollectionCount(0);
            int gen2 = GC.CollectionCount(2);
            int gen1 = GC.CollectionCount(1);
            int gen0After = GC.CollectionCount(0);
            if (gen0Before == gen0After)
            {
                return new(gen0After, gen1, gen2);
            }
        }

        return new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    private static void ThrowIfGcOccurred(GcSnapshot before, GcSnapshot after)
    {
        int gen0 = after.Gen0 - before.Gen0;
        int gen1 = after.Gen1 - before.Gen1;
        int gen2 = after.Gen2 - before.Gen2;

        if (gen0 != 0 || gen1 != 0 || gen2 != 0)
        {
            throw new FerrousAssertionException(
                $"Expected 0 garbage collections, but observed Gen0={gen0}, Gen1={gen1}, Gen2={gen2}.");
        }
    }

    private readonly struct GcSnapshot(int gen0, int gen1, int gen2)
    {
        public int Gen0 { get; } = gen0;

        public int Gen1 { get; } = gen1;

        public int Gen2 { get; } = gen2;
    }

    private sealed class TaskAllocRunner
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
                ThrowIfOverPerOpBudget(allocated, _iterations, _maxBytesPerOp);
            }
            else if (allocated > _maxBytes)
            {
                throw new FerrousAssertionException(
                    $"Expected at most {_maxBytes} allocated bytes across async execution, but allocated {allocated} bytes.");
            }

            _tcs.TrySetResult();
        }
    }

    private sealed class ValueTaskAllocRunner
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
                ThrowIfOverPerOpBudget(allocated, _iterations, _maxBytesPerOp);
            }
            else if (allocated > _maxBytes)
            {
                throw new FerrousAssertionException(
                    $"Expected at most {_maxBytes} allocated bytes across async execution, but allocated {allocated} bytes.");
            }

            _tcs.TrySetResult();
        }
    }

    private sealed class PrimingValueTaskSource : IValueTaskSource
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

    private readonly struct PreBoxAwaitable : ICriticalNotifyCompletion
    {
        public PreBoxAwaitable GetAwaiter() => this;

        public bool IsCompleted => false;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => continuation();

        public void UnsafeOnCompleted(Action continuation) => continuation();
    }
}
