using Ferrous.Concurrency;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Concurrency.Tests;

public sealed class SpscRingBufferTests
{
    [Fact]
    public void SingleAndBatchOperations_WraparoundPeekAndSplitGuard()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpscRingBuffer<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpscRingBuffer<int>(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpscRingBuffer.Create<int>(6));

        var ring = new SpscRingBuffer<string>(capacity: 4);
        Assert.Equal(4, ring.Capacity);
        Assert.Equal(0, ring.Count);
        Assert.True(ring.IsEmpty);
        Assert.False(ring.IsFull);
        Assert.False(ring.TryPeek(out _));
        Assert.False(ring.TryRead(out _));

        (SpscProducer<string> producer, SpscConsumer<string> consumer) = ring.Split();
        Assert.Throws<InvalidOperationException>(() => ring.Split());

        Assert.Equal(4, producer.Capacity);
        Assert.Equal(4, consumer.Capacity);
        Assert.True(consumer.IsEmpty);
        Assert.False(producer.IsFull);

        // Fill to capacity 4
        Assert.True(producer.TryWrite("a"));
        Assert.True(producer.TryWrite("b"));
        Assert.True(producer.TryWrite("c"));
        Assert.True(producer.TryWrite("d"));
        Assert.False(producer.TryWrite("e"));
        Assert.True(producer.IsFull);
        Assert.Equal(4, producer.Count);
        Assert.Equal(4, consumer.Count);

        // Peek does not remove
        Assert.True(consumer.TryPeek(out string? peek) && peek == "a");
        Assert.True(consumer.TryRead(out string? r1) && r1 == "a");
        Assert.True(consumer.TryRead(out string? r2) && r2 == "b");

        // Batch write wrapping around end of ring (slots 0, 1)
        string[] batchIn = ["e", "f", "g"];
        Assert.Equal(2, producer.TryWrite(batchIn));
        Assert.Equal(0, producer.TryWrite(ReadOnlySpan<string>.Empty));
        Assert.Equal(0, producer.TryWrite(batchIn)); // full again

        // Batch read wrapping around end of ring
        string[] batchOut = new string[4];
        Assert.Equal(0, consumer.TryRead(Span<string>.Empty));
        Assert.Equal(4, consumer.TryRead(batchOut));
        Assert.Equal(["c", "d", "e", "f"], batchOut);
        Assert.True(consumer.IsEmpty);
        Assert.Equal(0, consumer.TryRead(batchOut));
    }

    [Fact]
    public async Task MultiThreadedFifoOrdering_HighThroughputStress()
    {
        (SpscProducer<long> producer, SpscConsumer<long> consumer) = SpscRingBuffer.Create<long>(capacity: 64);
        const int TotalItems = 50_000;

        Task writeTask = Task.Factory.StartNew(() =>
        {
            for (long i = 0; i < TotalItems; i++)
            {
                while (!producer.TryWrite(i))
                {
                    Thread.SpinWait(1);
                }
            }
        }, TaskCreationOptions.LongRunning);

        Task readTask = Task.Factory.StartNew(() =>
        {
            long expected = 0;
            Span<long> chunk = stackalloc long[16];
            while (expected < TotalItems)
            {
                int n = consumer.TryRead(chunk);
                for (int i = 0; i < n; i++)
                {
                    Assert.Equal(expected++, chunk[i]);
                }

                if (n == 0)
                {
                    Thread.SpinWait(1);
                }
            }
        }, TaskCreationOptions.LongRunning);

        await Task.WhenAll(writeTask, readTask);
        Assert.True(consumer.IsEmpty);
    }

    [Fact]
    public void SteadyStateSingleAndBatchOps_AllocateZeroManagedBytes()
    {
        (SpscProducer<int> producer, SpscConsumer<int> consumer) = SpscRingBuffer.Create<int>(capacity: 32);
        int[] src = [1, 2, 3, 4, 5, 6, 7];
        int[] dst = new int[7];

        AllocAssert.PerOperation(
            () =>
            {
                _ = producer.TryWrite(42);
                _ = consumer.TryRead(out _);
                _ = producer.TryWrite(src);
                _ = consumer.TryRead(dst);
            },
            iterations: 1000,
            maxBytesPerOp: 0.0,
            warmupIterations: 8);
    }
}
