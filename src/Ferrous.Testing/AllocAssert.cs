namespace Ferrous.Testing;

/// <summary>
/// Runtime zero-allocation and allocation-budget assertions backed by
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/>.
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
}
