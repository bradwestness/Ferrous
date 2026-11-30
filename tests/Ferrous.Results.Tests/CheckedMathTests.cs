using Xunit;

namespace Ferrous.Results.Tests;

public sealed class CheckedMathTests
{
    [Fact]
    public void CheckedAdd_Sub_Mul_Div_ReturnSomeOrNoneOnOverflow()
    {
        Assert.Equal(Option<int>.Some(7), CheckedMath.CheckedAdd(3, 4));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedAdd(int.MaxValue, 1));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedAdd(int.MinValue, -1));

        Assert.Equal(Option<int>.Some(2), CheckedMath.CheckedSub(5, 3));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedSub(int.MinValue, 1));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedSub(int.MaxValue, -1));

        Assert.Equal(Option<int>.Some(0), CheckedMath.CheckedMul(0, int.MaxValue));
        Assert.Equal(Option<int>.Some(12), CheckedMath.CheckedMul(3, 4));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedMul(int.MaxValue, 2));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedMul(int.MinValue, -1));

        Assert.Equal(Option<int>.Some(5), CheckedMath.CheckedDiv(10, 2));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedDiv(10, 0));
        Assert.Equal(Option<int>.None, CheckedMath.CheckedDiv(int.MinValue, -1));
    }

    [Fact]
    public void SaturatingAdd_Sub_Mul_ClampToBounds()
    {
        Assert.Equal(7, CheckedMath.SaturatingAdd(3, 4));
        Assert.Equal(int.MaxValue, CheckedMath.SaturatingAdd(int.MaxValue, 10));
        Assert.Equal(int.MinValue, CheckedMath.SaturatingAdd(int.MinValue, -10));

        Assert.Equal(2, CheckedMath.SaturatingSub(5, 3));
        Assert.Equal(int.MinValue, CheckedMath.SaturatingSub(int.MinValue, 10));
        Assert.Equal(int.MaxValue, CheckedMath.SaturatingSub(int.MaxValue, -10));
        Assert.Equal(0u, CheckedMath.SaturatingSub(5u, 10u));

        Assert.Equal(12, CheckedMath.SaturatingMul(3, 4));
        Assert.Equal(int.MaxValue, CheckedMath.SaturatingMul(int.MaxValue, 2));
        Assert.Equal(int.MinValue, CheckedMath.SaturatingMul(int.MaxValue, -2));
    }
}
