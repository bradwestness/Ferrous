using System.Buffers;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class PooledBufferTests
{
    private sealed class TrackingArrayPool<T> : ArrayPool<T>
    {
        public int RentCount { get; private set; }
        public int ReturnCount { get; private set; }
        public bool? LastClearedFlag { get; private set; }
        public T[]? NextRentArray { get; set; }

        public override T[] Rent(int minimumLength)
        {
            RentCount++;
            if (NextRentArray is not null && NextRentArray.Length >= minimumLength)
            {
                T[] preset = NextRentArray;
                NextRentArray = null;
                return preset;
            }

            // Intentionally over-allocate like ArrayPool<T>.Shared to verify exact-length slicing.
            return new T[Math.Max(16, minimumLength * 2)];
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            ReturnCount++;
            LastClearedFlag = clearArray;
            if (clearArray)
            {
                Array.Clear(array);
            }
        }
    }

    [Fact]
    public void RentedBuffer_SlicesToExactRequestedLength_AndReturnsOnce()
    {
        var pool = new TrackingArrayPool<int>();

        RentedBuffer<int> buffer = RentedBuffer.Rent(5, pool);
        Assert.Equal(5, buffer.Length);
        Assert.False(buffer.IsEmpty);
        Assert.Equal(5, buffer.Span.Length);
        Assert.Equal(5, buffer.ReadOnlySpan.Length);
        Assert.Equal(1, pool.RentCount);

        buffer[0] = 10;
        buffer[4] = 50;
        Assert.Equal(10, buffer.ReadOnlySpan[0]);
        Assert.Equal(50, buffer[4]);

        buffer.Dispose();
        buffer.Dispose(); // idempotent

        Assert.Equal(1, pool.ReturnCount);
        Assert.False(pool.LastClearedFlag);
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.IsEmpty);
        Assert.True(buffer.Span.IsEmpty);
        Assert.True(buffer.ReadOnlySpan.IsEmpty);
    }

    [Fact]
    public void RentedBuffer_ZeroLength_DoesNotRent()
    {
        var pool = new TrackingArrayPool<int>();

        using RentedBuffer<int> buffer = RentedBuffer.Rent(0, pool);
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.IsEmpty);
        Assert.True(buffer.Span.IsEmpty);
        Assert.Equal(0, pool.RentCount);
        Assert.Equal(0, pool.ReturnCount);
    }

    [Fact]
    public void RentedBuffer_NegativeLength_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using RentedBuffer<int> _ = RentedBuffer.Rent<int>(-1);
        });
    }

    [Fact]
    public void RentedBuffer_RentCleared_ZeroesDirtyArray()
    {
        var pool = new TrackingArrayPool<int>
        {
            NextRentArray = [9, 9, 9, 9, 9, 9, 9, 9],
        };

        using RentedBuffer<int> buffer = RentedBuffer.RentCleared(4, pool, clearOnReturn: true);
        Assert.Equal([0, 0, 0, 0], buffer.ReadOnlySpan.ToArray());
        buffer[2] = 42;
        buffer.Clear();
        Assert.Equal(0, buffer[2]);
    }

    [Fact]
    public void RentedBuffer_ReferenceTypes_ClearOnReturnByDefault()
    {
        var pool = new TrackingArrayPool<string>();
        string[] backing = new string[16];
        pool.NextRentArray = backing;

        {
            using RentedBuffer<string> buffer = RentedBuffer.Rent(3, pool);
            buffer[0] = "secret";
        }

        Assert.Equal(1, pool.ReturnCount);
        Assert.True(pool.LastClearedFlag);
        Assert.Null(backing[0]);
    }

    [Fact]
    public void RentedBuffer_Default_IsSafeNoOp()
    {
        RentedBuffer<int> buffer = default;
        Assert.True(buffer.IsEmpty);
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.Span.IsEmpty);
        buffer.Dispose();
    }

    [Fact]
    public void SmallBuffer_StackOnlyPath_DoesNotPoolOrAllocate()
    {
        var pool = new TrackingArrayPool<int>();
        int[] batch = [3, 4, 5];

        // Warm up JIT
        RunStackOnly(pool, batch);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = RunStackOnly(pool, batch);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(36, sum);
        Assert.Equal(0, pool.RentCount);
        Assert.Equal(0, pool.ReturnCount);
        Assert.Equal(0, after - before);

        static int RunStackOnly(ArrayPool<int> trackingPool, ReadOnlySpan<int> items)
        {
            Span<int> initial = stackalloc int[8];
            using var buffer = new SmallBuffer<int>(initial, trackingPool);

            buffer.Add(1);
            buffer.Add(2);
            buffer.AddRange(items);
            Span<int> reserved = buffer.AppendSpan(3);
            reserved[0] = 6;
            reserved[1] = 7;
            reserved[2] = 8;

            int total = 0;
            foreach (int value in buffer.WrittenReadOnlySpan)
            {
                total += value;
            }

            return total;
        }
    }

    [Fact]
    public void SmallBuffer_SpillsToPool_AndReturnsAllRentedArrays()
    {
        var pool = new TrackingArrayPool<int>();
        Span<int> initial = stackalloc int[2];

        using (var buffer = new SmallBuffer<int>(initial, pool))
        {
            Assert.True(buffer.IsEmpty);
            Assert.False(buffer.IsPooled);
            Assert.Equal(2, buffer.Capacity);

            buffer.Add(10);
            buffer.Add(20);
            Assert.False(buffer.IsPooled);

            // Triggers first spill
            buffer.Add(30);
            Assert.True(buffer.IsPooled);
            Assert.Equal(1, pool.RentCount);
            Assert.Equal([10, 20, 30], buffer.ToArray());

            // Force a second growth spill beyond current rented capacity
            int triggerCount = buffer.Capacity + 5;
            buffer.EnsureCapacity(triggerCount);
            Assert.Equal(2, pool.RentCount);
            Assert.Equal(1, pool.ReturnCount);

            buffer[1] = 25;
            Assert.Equal(25, buffer.WrittenSpan[1]);
        }

        Assert.Equal(2, pool.ReturnCount);
    }

    [Fact]
    public void SmallBuffer_ReferenceTypeCapacityConstructor_ClearsSlotsAndDisposesOnce()
    {
        var pool = new TrackingArrayPool<string>();
        var buffer = new SmallBuffer<string>(4, pool);

        Assert.True(buffer.IsPooled);
        Assert.Equal(1, pool.RentCount);

        buffer.Add("a");
        buffer.Add("b");
        Assert.True(buffer.TryPop(out string? popped));
        Assert.Equal("b", popped);
        Assert.Equal(1, buffer.Count);

        buffer.Clear();
        Assert.True(buffer.IsEmpty);
        Assert.False(buffer.TryPop(out _));
        Assert.Empty(buffer.ToArray());

        buffer.AddRange([]);
        Assert.True(buffer.AppendSpan(0).IsEmpty);

        buffer.Dispose();
        buffer.Dispose(); // idempotent

        Assert.Equal(1, pool.ReturnCount);
        Assert.True(pool.LastClearedFlag);
    }

    [Fact]
    public void SmallBuffer_ZeroAndDefaultAndInvalidArguments()
    {
        var pool = new TrackingArrayPool<int>();

        using (var zero = new SmallBuffer<int>(0, pool))
        {
            Assert.False(zero.IsPooled);
            Assert.Equal(0, zero.Capacity);
            zero.Add(7);
            Assert.True(zero.IsPooled);
            Assert.Equal([7], zero.ToArray());
        }

        Assert.Equal(1, pool.RentCount);
        Assert.Equal(1, pool.ReturnCount);

        using (SmallBuffer<int> def = default)
        {
            def.Add(99);
            Assert.Equal([99], def.ToArray());
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var _ = new SmallBuffer<int>(-1);
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var b = new SmallBuffer<int>(0);
            _ = b.AppendSpan(-1);
        });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var b = new SmallBuffer<int>(0);
            b.EnsureCapacity(-1);
        });
    }

    [Fact]
    public void SmallBuffer_SelfAliasingAddRangeOnGrowth_PreservesDataWithoutUaf()
    {
        var pool = new TrackingArrayPool<string>();
        using var sb = new SmallBuffer<string>(initialCapacity: 4, pool: pool);
        for (int i = 0; i < 10; i++)
        {
            sb.Add($"item-{i}");
        }

        // Self-aliasing append triggering Grow() must copy items BEFORE returning/clearing old array
        sb.AddRange(sb.WrittenReadOnlySpan);
        Assert.Equal(20, sb.Count);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal($"item-{i}", sb[i]);
            Assert.Equal($"item-{i}", sb[i + 10]);
        }
    }

    [Fact]
    public void SmallBuffer_DefaultConstructedReferenceType_StillClearsOnReturn()
    {
        using SmallBuffer<string> def = default;
        def.Add("secret");
        Assert.Equal("secret", def[0]);
        // Disposing returns to ArrayPool<string>.Shared with clearArray: true (ShouldClearOnReturn == true when _clearMode == 0)
        def.Dispose();
        Assert.Equal(0, def.Count);
    }
}
