using Ferrous.Results;
using Xunit;

namespace Ferrous.Results.Tests;

public sealed class ResultRailwayTests
{
    [Fact]
    public void EnsureTapZipAndLinqWorkForResultAndOption()
    {
        int tapped = 0;
        string? tappedErr = null;

        Result<int, string> ok = Result.Ok<int, string>(10)
            .Ensure(x => x > 5, () => "too-small")
            .Tap(x => tapped = x)
            .TapErr(e => tappedErr = e);

        Assert.Equal(10, ok.Unwrap());
        Assert.Equal(10, tapped);
        Assert.Null(tappedErr);

        Result<int, string> failed = Result.Ok<int, string>(2)
            .Ensure(x => x > 5, () => "too-small")
            .TapErr(e => tappedErr = e);
        Assert.Equal("too-small", failed.UnwrapErr());
        Assert.Equal("too-small", tappedErr);

        Result<(int First, string Second), string> zipped = Result.Ok<int, string>(1).Zip(Result.Ok<string, string>("a"));
        Assert.Equal((1, "a"), zipped.Unwrap());

        int optTapped = 0;
        Option<(int First, string Second)> optZip = Option.Some(7)
            .Tap(x => optTapped = x)
            .Zip(Option.Some("ok"));
        Assert.Equal(7, optTapped);
        Assert.Equal((7, "ok"), optZip.Unwrap());

        Result<int, string> linqResult =
            from a in Result.Ok<int, string>(20)
            from b in Result.Ok<int, string>(22)
            select a + b;
        Assert.Equal(42, linqResult.Unwrap());

        Option<int> linqOpt =
            from a in Option.Some(3)
            from b in Option.Some(4)
            select a * b;
        Assert.Equal(12, linqOpt.Unwrap());

        Option<int> linqNone =
            from a in Option.Some(3)
            from b in Option.None<int>()
            select a * b;
        Assert.True(linqNone.IsNone);
    }

    [Fact]
    public async Task AsyncRailwayAndAsyncLinqShortCircuitCleanly()
    {
        int observed = 0;

        Result<string, string> chained = await Task.FromResult(Result.Ok<int, string>(10))
            .EnsureAsync(x => x > 0, () => "non-positive")
            .BindAsync(x => Task.FromResult(Result.Ok<int, string>(x * 2)))
            .TapAsync(x =>
            {
                observed = x;
                return Task.CompletedTask;
            })
            .MapAsync(x => Task.FromResult($"val={x}"))
            .MapErrAsync(e => $"ERR:{e}");

        Assert.Equal("val=20", chained.Unwrap());
        Assert.Equal(20, observed);

        Result<string, string> shortCircuit = await Result.Err<int, string>("boom")
            .BindAsync(x => Task.FromResult(Result.Ok<int, string>(x * 2)))
            .MapAsync(x => $"val={x}")
            .MapErrAsync(e => $"ERR:{e}");
        Assert.Equal("ERR:boom", shortCircuit.UnwrapErr());

        Result<int, string> asyncLinq = await (
            from a in Task.FromResult(Result.Ok<int, string>(10))
            from b in Task.FromResult(Result.Ok<int, string>(a + 5))
            select a + b);
        Assert.Equal(25, asyncLinq.Unwrap());

        Result<int, string> asyncLinqErr = await (
            from a in Task.FromResult(Result.Err<int, string>("nope"))
            from b in Task.FromResult(Result.Ok<int, string>(a + 5))
            select a + b);
        Assert.Equal("nope", asyncLinqErr.UnwrapErr());

        Option<string> optAsync = await Task.FromResult(Option.Some(5))
            .BindAsync(x => Task.FromResult(Option.Some(x + 1)))
            .MapAsync(x => Task.FromResult($"n={x}"));
        Assert.Equal("n=6", optAsync.Unwrap());

        Option<string> optNone = await Task.FromResult(Option.None<int>())
            .BindAsync(x => Task.FromResult(Option.Some(x + 1)))
            .MapAsync(x => Task.FromResult($"n={x}"));
        Assert.True(optNone.IsNone);
    }
}
