using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class ScopedAndFixedCollectionsTests
{
    [Fact]
    public void ScopedValue_RestoresOnDisposeAndException_AndSupportsDismiss()
    {
        int flag = 1;

        {
            using ScopedValue<int> guard = ScopedValue.Set(ref flag, 99);
            Assert.True(guard.IsActive);
            Assert.Equal(1, guard.PreviousValue);
            Assert.Equal(99, flag);
        }

        Assert.Equal(1, flag);

        // Dismiss leaves temporary value in place
        {
            using ScopedValue<int> guard = ScopedValue.Set(ref flag, 42);
            guard.Dismiss();
            Assert.False(guard.IsActive);
        }

        Assert.Equal(42, flag);

        // Restores on exception unwind
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using ScopedValue<int> _ = ScopedValue.Set(ref flag, 777);
            Assert.Equal(777, flag);
            throw new InvalidOperationException("boom");
        }));

        Assert.Equal(42, flag);

        // Default and double dispose are safe no-ops
        ScopedValue<int> def = default;
        Assert.False(def.IsActive);
        def.Dispose();

        ScopedValue<int> manual = ScopedValue.Set(ref flag, 5);
        manual.Dispose();
        flag = 100;
        manual.Dispose(); // idempotent, must not overwrite 100
        Assert.Equal(100, flag);
    }

    [Fact]
    public void Mem_ReplaceTakeSwap_WorkWithZeroAllocation()
    {
        string? handle = "resource";
        string? taken = Mem.Take(ref handle);
        Assert.Equal("resource", taken);
        Assert.Null(handle);

        int value = 10;
        int prev = Mem.Replace(ref value, 20);
        Assert.Equal(10, prev);
        Assert.Equal(20, value);

        int a = 1;
        int b = 2;
        Mem.Swap(ref a, ref b);
        Assert.Equal(2, a);
        Assert.Equal(1, b);
    }

    [Fact]
    public void FixedList_PushPopRangeClear_AndZeroAlloc()
    {
        int[] batch = [2, 3];

        // Warm up JIT
        _ = RunStackFixedList(batch);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = RunStackFixedList(batch);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(6, sum);
        Assert.Equal(0, after - before);

        // Reference type clearing
        string[] backing = new string[3];
        var refs = new FixedList<string>(backing);
        Assert.True(refs.IsEmpty);
        Assert.False(refs.IsFull);
        Assert.Equal(3, refs.Capacity);
        Assert.Equal(3, refs.RemainingCapacity);

        Assert.True(refs.TryPush("a"));
        Assert.True(refs.TryPush("b"));
        Assert.False(refs.TryPushRange(["c", "d"])); // atomic reject
        Assert.Equal(2, refs.Count);

        Assert.True(refs.TryPush("c"));
        Assert.True(refs.IsFull);
        Assert.False(refs.TryPush("overflow"));

        refs[1] = "B";
        Assert.Equal("B", refs.WrittenReadOnlySpan[1]);

        Assert.True(refs.TryPop(out string? popped));
        Assert.Equal("c", popped);
        Assert.Null(backing[2]);

        refs.Clear();
        Assert.True(refs.IsEmpty);
        Assert.Null(backing[0]);
        Assert.Null(backing[1]);
        Assert.False(refs.TryPop(out _));

        static int RunStackFixedList(ReadOnlySpan<int> items)
        {
            Span<int> storage = stackalloc int[4];
            var list = new FixedList<int>(storage);
            list.TryPush(1);
            list.TryPushRange(items);

            int acc = 0;
            foreach (int x in list.WrittenSpan)
            {
                acc += x;
            }

            return acc;
        }
    }

    [Fact]
    public void FixedRingBuffer_FifoWrapOverwriteClear_AndEdgeCases()
    {
        Span<int> storage = stackalloc int[3];
        var ring = new FixedRingBuffer<int>(storage);

        Assert.True(ring.IsEmpty);
        Assert.False(ring.IsFull);
        Assert.Equal(3, ring.Capacity);
        Assert.False(ring.TryPeek(out _));
        Assert.False(ring.TryDequeue(out _));

        // CopyTo on empty is a no-op
        ring.CopyTo(Span<int>.Empty);

        Assert.True(ring.TryEnqueue(10));
        Assert.True(ring.TryEnqueue(20));
        Assert.True(ring.TryEnqueue(30));
        Assert.True(ring.IsFull);
        Assert.False(ring.TryEnqueue(40));

        Assert.True(ring.TryPeek(out int peeked));
        Assert.Equal(10, peeked);
        Assert.Equal(10, ring[0]);
        Assert.Equal(30, ring[2]);

        // Overwrite oldest (10 -> dropped; buffer is now [20, 30, 40] wrapped)
        ring.EnqueueOverwrite(40);
        Assert.Equal(3, ring.Count);
        Assert.Equal(20, ring[0]);
        Assert.Equal(30, ring[1]);
        Assert.Equal(40, ring[2]);

        Span<int> snapshot = stackalloc int[3];
        ring.CopyTo(snapshot);
        Assert.Equal([20, 30, 40], snapshot.ToArray());

        Assert.True(ring.TryDequeue(out int first));
        Assert.Equal(20, first);
        Assert.True(ring.TryEnqueue(50));
        ring.CopyTo(snapshot);
        Assert.Equal([30, 40, 50], snapshot.ToArray());

        // Reference type wrap-around clearing
        string[] refStorage = new string[3];
        var refRing = new FixedRingBuffer<string>(refStorage);
        refRing.EnqueueOverwrite("a");
        refRing.EnqueueOverwrite("b");
        refRing.EnqueueOverwrite("c");
        refRing.EnqueueOverwrite("d"); // wraps head to index 1
        Assert.True(refRing.TryDequeue(out string? dequeued));
        Assert.Equal("b", dequeued);
        Assert.Null(refStorage[1]);

        refRing.Clear();
        Assert.True(refRing.IsEmpty);
        Assert.All(refStorage, Assert.Null);

        // Exception paths
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            Span<int> s = stackalloc int[2];
            var r = new FixedRingBuffer<int>(s);
            r.TryEnqueue(1);
            _ = r[1];
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            Span<int> s = stackalloc int[2];
            var r = new FixedRingBuffer<int>(s);
            _ = r[-1];
        });

        Assert.Throws<ArgumentException>(() =>
        {
            Span<int> s = stackalloc int[2];
            var r = new FixedRingBuffer<int>(s);
            r.TryEnqueue(1);
            r.TryEnqueue(2);
            Span<int> tooSmall = stackalloc int[1];
            r.CopyTo(tooSmall);
        });

        Assert.Throws<InvalidOperationException>(() =>
        {
            var zero = new FixedRingBuffer<int>(Span<int>.Empty);
            zero.EnqueueOverwrite(1);
        });

        // CopyTo rejects overlapping destination span to prevent silent self-corruption
        Assert.Throws<ArgumentException>(() =>
        {
            Span<int> storage = [0, 0, 0, 0];
            var overlapRing = new FixedRingBuffer<int>(storage);
            for (int i = 1; i <= 5; i++)
            {
                overlapRing.EnqueueOverwrite(i);
            }

            overlapRing.CopyTo(storage);
        });
    }
}
