using Xunit;

namespace Ferrous.Results.Tests;

public sealed class SpanExtensionsTests
{
    [Fact]
    public void TrySplitOnce_Char_SplitsOnFirstSeparator()
    {
        Assert.True("key=a=b".AsSpan().TrySplitOnce('=', out ReadOnlySpan<char> left, out ReadOnlySpan<char> right));
        Assert.Equal("key", left.ToString());
        Assert.Equal("a=b", right.ToString());

        Assert.True("=value".AsSpan().TrySplitOnce('=', out left, out right));
        Assert.True(left.IsEmpty);
        Assert.Equal("value", right.ToString());

        Assert.True("key=".AsSpan().TrySplitOnce('=', out left, out right));
        Assert.Equal("key", left.ToString());
        Assert.True(right.IsEmpty);

        Assert.False("noseparator".AsSpan().TrySplitOnce('=', out left, out right));
        Assert.True(left.IsEmpty);
        Assert.True(right.IsEmpty);
    }

    [Fact]
    public void TrySplitOnce_Sequence_SplitsOnFirstOccurrence()
    {
        Assert.True("Content-Type: text/plain: extra".AsSpan().TrySplitOnce(": ".AsSpan(), out ReadOnlySpan<char> left, out ReadOnlySpan<char> right));
        Assert.Equal("Content-Type", left.ToString());
        Assert.Equal("text/plain: extra", right.ToString());

        Assert.False("abc".AsSpan().TrySplitOnce(ReadOnlySpan<char>.Empty, out left, out right));
        Assert.True(left.IsEmpty);
        Assert.True(right.IsEmpty);

        Assert.False("abc".AsSpan().TrySplitOnce("::".AsSpan(), out left, out right));
        Assert.True(left.IsEmpty);
        Assert.True(right.IsEmpty);
    }

    [Fact]
    public void TryRSplitOnce_SplitsOnLastOccurrence()
    {
        Assert.True("a/b/c.txt".AsSpan().TryRSplitOnce('/', out ReadOnlySpan<char> left, out ReadOnlySpan<char> right));
        Assert.Equal("a/b", left.ToString());
        Assert.Equal("c.txt", right.ToString());

        Assert.False("filename".AsSpan().TryRSplitOnce('/', out left, out right));
        Assert.True(left.IsEmpty);
        Assert.True(right.IsEmpty);

        Assert.True("ns::sub::Type".AsSpan().TryRSplitOnce("::".AsSpan(), out left, out right));
        Assert.Equal("ns::sub", left.ToString());
        Assert.Equal("Type", right.ToString());

        Assert.False("abc".AsSpan().TryRSplitOnce(ReadOnlySpan<char>.Empty, out left, out right));
        Assert.False("abc".AsSpan().TryRSplitOnce("::".AsSpan(), out left, out right));
    }

    [Fact]
    public void Windows_YieldsOverlappingSlices()
    {
        int[] data = [1, 2, 3, 4, 5];
        ReadOnlySpan<int> ro = data;
        List<int[]> collected = [];

        foreach (ReadOnlySpan<int> window in ro.Windows(3))
        {
            collected.Add(window.ToArray());
        }

        Assert.Equal(3, collected.Count);
        Assert.Equal([1, 2, 3], collected[0]);
        Assert.Equal([2, 3, 4], collected[1]);
        Assert.Equal([3, 4, 5], collected[2]);

        // Span<T> overload
        int spanWindowCount = 0;
        foreach (ReadOnlySpan<int> window in data.AsSpan().Windows(5))
        {
            spanWindowCount++;
            Assert.Equal([1, 2, 3, 4, 5], window.ToArray());
        }

        Assert.Equal(1, spanWindowCount);

        // Size larger than source yields zero windows
        int emptyCount = 0;
        foreach (ReadOnlySpan<int> _ in ro.Windows(6))
        {
            emptyCount++;
        }

        Assert.Equal(0, emptyCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = data.AsSpan().Windows(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = ((ReadOnlySpan<int>)data).Windows(-2));
    }

    [Fact]
    public void Chunks_YieldsNonOverlappingSlices_AndSupportsMutableChunks()
    {
        int[] data = [1, 2, 3, 4, 5];
        ReadOnlySpan<int> ro = data;
        List<int[]> roChunks = [];

        foreach (ReadOnlySpan<int> chunk in ro.Chunks(2))
        {
            roChunks.Add(chunk.ToArray());
        }

        Assert.Equal(3, roChunks.Count);
        Assert.Equal([1, 2], roChunks[0]);
        Assert.Equal([3, 4], roChunks[1]);
        Assert.Equal([5], roChunks[2]);

        // Empty span yields zero chunks
        int emptyRo = 0;
        foreach (ReadOnlySpan<int> _ in ReadOnlySpan<int>.Empty.Chunks(2))
        {
            emptyRo++;
        }

        Assert.Equal(0, emptyRo);

        // Mutable Span<T>.Chunks(2)
        int multiplier = 1;
        foreach (Span<int> chunk in data.AsSpan().Chunks(2))
        {
            for (int i = 0; i < chunk.Length; i++)
            {
                chunk[i] *= multiplier;
            }

            multiplier++;
        }

        Assert.Equal([1, 2, 6, 8, 15], data);

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = ((ReadOnlySpan<int>)data).Chunks(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = data.AsSpan().Chunks(-1));
    }

    [Fact]
    public void SpanExtensions_AreZeroAllocation()
    {
        int[] numbers = [1, 2, 3, 4, 5, 6];
        string header = "X-Request-Id: abc-123";

        // Warm up JIT
        _ = RunAll(header, numbers);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = RunAll(header, numbers);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.True(checksum > 0);
        Assert.Equal(0, after - before);

        static int RunAll(string text, int[] arr)
        {
            int acc = 0;
            if (text.AsSpan().TrySplitOnce(": ".AsSpan(), out ReadOnlySpan<char> k, out ReadOnlySpan<char> v))
            {
                acc += k.Length + v.Length;
            }

            if (v.TryRSplitOnce('-', out ReadOnlySpan<char> p, out ReadOnlySpan<char> s))
            {
                acc += p.Length + s.Length;
            }

            foreach (ReadOnlySpan<int> w in ((ReadOnlySpan<int>)arr).Windows(3))
            {
                acc += w[0] + w[1] + w[2];
            }

            foreach (ReadOnlySpan<int> c in ((ReadOnlySpan<int>)arr).Chunks(2))
            {
                acc += c.Length;
            }

            return acc;
        }
    }
}
