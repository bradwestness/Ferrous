using Xunit;

namespace Ferrous.Results.Tests;

public sealed class RefinedTypesAndSafeGetTests
{
    [Fact]
    public void NonZero_ValidatesAndCompares()
    {
        Assert.True(NonZero<int>.TryCreate(0).IsNone);
        NonZero<int> a = NonZero<int>.TryCreate(5).Unwrap();
        NonZero<int> b = NonZero<int>.TryCreate(10).Unwrap();

        Assert.Equal(5, a.Value);
        Assert.True(a < b);
        Assert.True(a <= b);
        Assert.True(b > a);
        Assert.True(b >= a);
        Assert.True(a != b);
        Assert.Equal("5", a.ToString());
        Assert.Equal(a.GetHashCode(), NonZero<int>.TryCreate(5).Unwrap().GetHashCode());

        NonZero<int> uninit = default;
        Assert.Throws<InvalidOperationException>(() => _ = uninit.Value);
    }

    [Fact]
    public void NonEmptyString_ValidatesAndCompares()
    {
        Assert.True(NonEmptyString.TryCreate(null).IsNone);
        Assert.True(NonEmptyString.TryCreate("   ").IsNone);

        NonEmptyString a = NonEmptyString.TryCreate("alpha").Unwrap();
        NonEmptyString b = NonEmptyString.TryCreate("beta").Unwrap();

        Assert.Equal("alpha", a.Value);
        Assert.Equal(5, a.Length);
        Assert.True(a < b);
        Assert.True(a <= b);
        Assert.True(b > a);
        Assert.True(b >= a);
        Assert.True(a != b);
        Assert.Equal("alpha", a.ToString());

        NonEmptyString uninit = default;
        Assert.Throws<InvalidOperationException>(() => _ = uninit.Value);
    }

    [Fact]
    public void NonEmptyList_ValidatesAndEnumerates()
    {
        Assert.True(NonEmptyList<int>.TryCreate(null).IsNone);
        Assert.True(NonEmptyList<int>.TryCreate([]).IsNone);

        NonEmptyList<int> list = NonEmptyList<int>.Create(1, 2, 3);
        Assert.Equal(1, list.Head);
        Assert.Equal(3, list.Count);
        Assert.Equal(2, list[1]);
        Assert.Equal([1, 2, 3], list.ToArray());

        int[] seed = [10, 20];
        NonEmptyList<int> fromEnum = NonEmptyList<int>.TryCreate(seed).Unwrap();
        Assert.Equal(10, fromEnum.Head);
        Assert.Equal(2, fromEnum.Count);
    }

    [Fact]
    public void SafeGet_Extensions_ReturnSomeOrNone()
    {
        int[] arr = [10, 20, 30];
        Assert.Equal(Option<int>.Some(20), arr.Get(1));
        Assert.Equal(Option<int>.None, arr.Get(-1));
        Assert.Equal(Option<int>.None, arr.Get(5));

        ReadOnlySpan<int> roSpan = arr;
        Assert.Equal(Option<int>.Some(10), roSpan.Get(0));
        Assert.Equal(Option<int>.None, roSpan.Get(9));

        Span<int> span = arr;
        Assert.Equal(Option<int>.Some(30), span.Get(2));
        Assert.Equal(Option<int>.None, span.Get(-1));

        List<int> list = [1, 2];
        Assert.Equal(Option<int>.Some(2), list.Get(1));
        Assert.Equal(Option<int>.None, list.Get(2));

        IReadOnlyList<int> roList = list;
        Assert.Equal(Option<int>.Some(1), roList.Get(0));
        Assert.Equal(Option<int>.None, roList.Get(3));

        var dict = new Dictionary<string, int> { ["a"] = 42 };
        Assert.Equal(Option<int>.Some(42), dict.Get("a"));
        Assert.Equal(Option<int>.None, dict.Get("missing"));

        IReadOnlyDictionary<string, int> roDict = dict;
        Assert.Equal(Option<int>.Some(42), roDict.Get("a"));
        Assert.Equal(Option<int>.None, roDict.Get("missing"));
    }
}
