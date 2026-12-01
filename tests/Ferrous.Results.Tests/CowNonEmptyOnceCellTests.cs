using Xunit;

namespace Ferrous.Results.Tests;

public sealed class CowNonEmptyOnceCellTests
{
    [Fact]
    public void CowStr_BorrowedAndOwnedFastPaths_AreZeroAllocWhenBorrowed()
    {
        const string input = "clean-identifier";

        // Warm up JIT
        _ = Normalize(input);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int len = MeasureBorrowed(input);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(input.Length, len);
        Assert.Equal(0, after - before);

        CowStr borrowed = CowStr.Borrowed("hello".AsSpan());
        Assert.True(borrowed.IsBorrowed);
        Assert.False(borrowed.IsOwned);
        Assert.False(borrowed.IsEmpty);
        Assert.Equal(5, borrowed.Length);
        Assert.True(borrowed.Equals("hello".AsSpan()));
        Assert.Equal("hello", borrowed.ToOwned());

        string existing = "owned-text";
        CowStr owned = existing; // implicit string conversion
        Assert.True(owned.IsOwned);
        Assert.False(owned.IsBorrowed);
        Assert.Same(existing, owned.ToOwned());
        Assert.Same(existing, owned.ToString());
        Assert.True(owned.Equals(CowStr.Borrowed(existing.AsSpan())));

        CowStr implicitSpan = "abc".AsSpan();
        Assert.True(implicitSpan.IsBorrowed);
        Assert.Equal("abc", implicitSpan.ToString());

        Assert.True(CowStr.Borrowed(ReadOnlySpan<char>.Empty).IsEmpty);
        Assert.Throws<ArgumentNullException>(() => _ = CowStr.Owned(null!));

        static CowStr Normalize(ReadOnlySpan<char> text)
        {
            return text.IndexOf(' ') < 0 ? CowStr.Borrowed(text) : CowStr.Owned(text.ToString().Replace(' ', '_'));
        }

        static int MeasureBorrowed(string value)
        {
            CowStr cow = Normalize(value.AsSpan());
            return cow.AsSpan().Length;
        }
    }

    [Fact]
    public void CowMemory_BorrowedAndOwned_EqualityAndOwnership()
    {
        int[] source = [1, 2, 3];
        CowMemory<int> borrowed = CowMemory.Borrowed<int>(source.AsMemory(0, 2));
        Assert.True(borrowed.IsBorrowed);
        Assert.False(borrowed.IsOwned);
        Assert.False(borrowed.IsEmpty);
        Assert.Equal(2, borrowed.Length);
        Assert.Equal([1, 2], borrowed.Memory.ToArray());
        Assert.Equal([1, 2], borrowed.ToOwned());

        int[] ownedArr = [1, 2];
        CowMemory<int> owned = CowMemory.Owned(ownedArr);
        Assert.True(owned.IsOwned);
        Assert.False(owned.IsBorrowed);
        Assert.Same(ownedArr, owned.ToOwned());
        Assert.Equal(2, owned.Memory.Length);

        Assert.True(borrowed == owned);
        Assert.False(borrowed != owned);
        Assert.True(borrowed.Equals((object)owned));
        Assert.False(borrowed.Equals("other"));
        Assert.Equal(borrowed.GetHashCode(), owned.GetHashCode());

        Assert.True(CowMemory.Borrowed<int>(ReadOnlyMemory<int>.Empty).IsEmpty);
        Assert.Throws<ArgumentNullException>(() => _ = CowMemory.Owned<int>(null!));
    }

    [Fact]
    public void NonEmptyReadOnlySpan_AndNonEmptySpan_ValidateHeadTailLengthAndEnumeration()
    {
        Assert.False(NonEmptyReadOnlySpan<int>.TryCreate(ReadOnlySpan<int>.Empty, out _));
        Assert.False(NonEmptySpan<int>.TryCreate(Span<int>.Empty, out _));
        Assert.Throws<ArgumentException>(() => _ = NonEmptyReadOnlySpan<int>.Create(ReadOnlySpan<int>.Empty));
        Assert.Throws<ArgumentException>(() => _ = NonEmptySpan<int>.Create(Span<int>.Empty));

        int[] data = [10, 20, 30];
        Assert.True(NonEmptyReadOnlySpan<int>.TryCreate(data, out NonEmptyReadOnlySpan<int> ro));
        Assert.Equal(10, ro.Head);
        Assert.Equal([20, 30], ro.Tail.ToArray());
        Assert.Equal(3, ro.Length.Value);
        Assert.Equal(3, ro.Count);
        Assert.Equal(20, ro[1]);

        ReadOnlySpan<int> implicitRo = ro;
        Assert.Equal(3, implicitRo.Length);

        int roSum = 0;
        foreach (int item in ro)
        {
            roSum += item;
        }

        Assert.Equal(60, roSum);

        NonEmptySpan<int> mutable = NonEmptySpan<int>.Create(data);
        mutable.Head = 100;
        mutable[2] = 300;
        Assert.Equal(100, mutable.Head);
        Assert.Equal([20, 300], mutable.Tail.ToArray());
        Assert.Equal(3, mutable.Length.Value);
        Assert.Equal(3, mutable.Count);

        Span<int> asSpan = mutable;
        ReadOnlySpan<int> asRoSpan = mutable;
        NonEmptyReadOnlySpan<int> asNeRo = mutable;
        Assert.Equal(100, asSpan[0]);
        Assert.Equal(100, asRoSpan[0]);
        Assert.Equal(100, asNeRo.Head);

        int mutSum = 0;
        foreach (int item in mutable)
        {
            mutSum += item;
        }

        Assert.Equal(420, mutSum);

        // Default instances throw
        Assert.Throws<InvalidOperationException>(() =>
        {
            NonEmptyReadOnlySpan<int> def = default;
            _ = def.Head;
        });

        Assert.Throws<InvalidOperationException>(() =>
        {
            NonEmptySpan<int> def = default;
            _ = def.Head;
        });
    }

    [Fact]
    public void OnceCell_LazyInitTrySetTake_WorkWithoutLocks()
    {
        var cell = default(OnceCell<string>);
        Assert.False(cell.IsInitialized);
        Assert.False(cell.TryGet(out _));
        Assert.Equal(Option<string>.None, cell.Get());
        Assert.Equal(Option<string>.None, cell.Take());

        Assert.True(cell.TrySet("first"));
        Assert.False(cell.TrySet("second"));
        Assert.True(cell.IsInitialized);
        Assert.True(cell.TryGet(out string? value));
        Assert.Equal("first", value);
        Assert.Equal(Option<string>.Some("first"), cell.Get());

        // Take resets cell
        Assert.Equal(Option<string>.Some("first"), cell.Take());
        Assert.False(cell.IsInitialized);

        int calls = 0;
        string v1 = cell.GetOrInit(() =>
        {
            calls++;
            return "computed";
        });
        string v2 = cell.GetOrInit(() =>
        {
            calls++;
            return "never";
        });

        Assert.Equal("computed", v1);
        Assert.Equal("computed", v2);
        Assert.Equal(1, calls);

        // Stateless overload
        var intCell = default(OnceCell<int>);
        int result = intCell.GetOrInit(21, static x => x * 2);
        Assert.Equal(42, result);
        Assert.Equal(42, intCell.GetOrInit(99, static x => x * 2));

        Assert.Throws<ArgumentNullException>(() => _ = cell.GetOrInit(null!));
        Assert.Throws<ArgumentNullException>(() => _ = intCell.GetOrInit(1, null!));
    }
}
