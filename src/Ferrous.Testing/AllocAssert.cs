using System.Globalization;
using System.Runtime.CompilerServices;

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

    internal static void ThrowIfOverPerOpBudget(long allocated, int iterations, double maxBytesPerOp)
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
}
