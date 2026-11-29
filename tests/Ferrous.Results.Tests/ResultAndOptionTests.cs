using System.Globalization;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Results.Tests;

public sealed class OptionTests
{
    [Fact]
    public void Some_ExposesValueAndCombinators()
    {
        Option<int> option = Option.Some(21);

        Assert.True(option.IsSome);
        Assert.False(option.IsNone);
        Assert.True(option.TryGetValue(out int value));
        Assert.Equal(21, value);
        Assert.Equal(21, option.Unwrap());
        Assert.Equal(42, option.Map(x => x * 2).Unwrap());
        Assert.Equal("21", option.Match(x => x.ToString(CultureInfo.InvariantCulture), () => "none"));
    }

    [Fact]
    public void None_BehavesSafely()
    {
        Option<int> option = Option<int>.None;

        Assert.False(option.IsSome);
        Assert.True(option.IsNone);
        Assert.False(option.TryGetValue(out _));
        Assert.Equal(99, option.UnwrapOr(99));
        Assert.Equal(100, option.UnwrapOrElse(() => 100));
        Assert.Throws<InvalidOperationException>(() => option.Unwrap());
        Assert.Throws<InvalidOperationException>(() => option.Expect("missing value"));
    }

    [Fact]
    public void Filter_AndThen_And_OkOr_WorkAsExpected()
    {
        Option<int> filteredOut = Option.Some(5).Filter(x => x > 10);
        Assert.True(filteredOut.IsNone);

        Option<string> chained = Option.Some(10)
            .Filter(x => x > 5)
            .AndThen(x => Option.Some($"n={x}"));
        Assert.Equal("n=10", chained.Unwrap());

        Result<int, string> err = Option<int>.None.OkOr("not found");
        Assert.True(err.IsErr);
        Assert.Equal("not found", err.UnwrapErr());
    }

    [Fact]
    public void FromNullable_HandlesReferenceAndValueTypes()
    {
        Assert.True(Option.FromNullable<string>(null).IsNone);
        Assert.Equal("hi", Option.FromNullable("hi").Unwrap());

        int? missing = null;
        int? present = 7;
        Assert.True(Option.FromNullable(missing).IsNone);
        Assert.Equal(7, Option.FromNullable(present).Unwrap());
    }

    [Fact]
    public void Equality_MatchesStructuralSemantics()
    {
        Assert.Equal(Option.Some(42), Option<int>.Some(42));
        Assert.NotEqual(Option.Some(42), Option.Some(43));
        Assert.NotEqual(Option.Some(0), Option<int>.None);
        Assert.Equal(Option<int>.None, default);
        Assert.Equal(Option.None<int>(), default);
        Assert.True(Option.Some(42) == Option<int>.Some(42));
        Assert.True(Option.Some(42) != Option.Some(43));
        Assert.True(Option.Some(42).Equals((object)Option.Some(42)));
        Assert.False(Option.Some(42).Equals("not an option"));
        Assert.Equal(Option.Some(42).GetHashCode(), Option<int>.Some(42).GetHashCode());
        Assert.Equal(0, Option<int>.None.GetHashCode());
        Assert.Equal("Some(42)", Option.Some(42).ToString());
        Assert.Equal("None", Option<int>.None.ToString());
    }

    [Fact]
    public void Option_CoversActionMatchAndAllFallbackBranches()
    {
        int observed = 0;
        Option.Some(5).Match(v => observed = v, () => observed = -1);
        Assert.Equal(5, observed);

        Option<int>.None.Match(v => observed = v, () => observed = -1);
        Assert.Equal(-1, observed);

        Assert.Equal(5, Option.Some(5).Expect("present"));
        Assert.Equal(5, Option.Some(5).UnwrapOr(99));
        Assert.Equal(5, Option.Some(5).UnwrapOrElse(() => 99));
        Assert.True(Option<int>.None.Map(x => x * 2).IsNone);
        Assert.True(Option<int>.None.AndThen(x => Option.Some(x)).IsNone);
        Assert.True(Option<int>.None.Filter(_ => true).IsNone);
        Assert.Equal("none", Option<int>.None.Match(x => x.ToString(CultureInfo.InvariantCulture), () => "none"));

        Assert.Equal(5, Option.Some(5).OkOr("err").Unwrap());
        Assert.Equal(5, Option.Some(5).OkOrElse(() => "err").Unwrap());
        Assert.Equal("lazy-err", Option<int>.None.OkOrElse(() => "lazy-err").UnwrapErr());
    }
}

public sealed class ResultTests
{
    [Fact]
    public void Ok_ExposesValueAndCombinators()
    {
        Result<int, string> result = Result.Ok<int, string>(10);

        Assert.True(result.IsOk);
        Assert.False(result.IsErr);
        Assert.False(result.IsUninitialized);
        Assert.True(result.TryGetOk(out int ok));
        Assert.Equal(10, ok);
        Assert.False(result.TryGetErr(out _));
        Assert.Equal(10, result.Unwrap());
        Assert.Equal(10, result.Expect("ok"));
        Assert.Equal(10, result.UnwrapOr(99));
        Assert.Equal(10, result.UnwrapOrElse(_ => 99));
        Assert.Equal(20, result.Map(x => x * 2).Unwrap());
        Assert.Equal(10, result.MapErr(e => e.Length).Unwrap());
        Assert.Equal(15, result.AndThen(x => Result.Ok<int, string>(x + 5)).Unwrap());
        Assert.Equal(10, result.OrElse(_ => Result.Ok<int, int>(0)).Unwrap());
        Assert.Equal("ok:10", result.Match(x => $"ok:{x}", e => $"err:{e}"));
        Assert.Equal(Option.Some(10), result.OkOption());
        Assert.True(result.ErrOption().IsNone);
        Assert.Throws<InvalidOperationException>(() => result.UnwrapErr());
        Assert.Throws<InvalidOperationException>(() => result.ExpectErr("expected err"));
    }

    [Fact]
    public void Err_ExposesErrorAndRecovery()
    {
        Result<int, string> result = Result.Err<int, string>("bad input");

        Assert.False(result.IsOk);
        Assert.True(result.IsErr);
        Assert.False(result.TryGetOk(out _));
        Assert.True(result.TryGetErr(out string? err));
        Assert.Equal("bad input", err);
        Assert.Equal("bad input", result.UnwrapErr());
        Assert.Equal("bad input", result.ExpectErr("err"));
        Assert.Equal(42, result.UnwrapOr(42));
        Assert.Equal(9, result.UnwrapOrElse(e => e.Length));
        Assert.Equal("bad input", result.Map(x => x * 2).UnwrapErr());
        Assert.Equal("BAD INPUT", result.MapErr(e => e.ToUpperInvariant()).UnwrapErr());
        Assert.Equal("bad input", result.AndThen(x => Result.Ok<int, string>(x + 1)).UnwrapErr());
        Assert.Equal(123, result.OrElse(_ => Result.Ok<int, int>(123)).Unwrap());
        Assert.Equal("err:bad input", result.Match(x => $"ok:{x}", e => $"err:{e}"));
        Assert.True(result.OkOption().IsNone);
        Assert.Equal(Option.Some("bad input"), result.ErrOption());
        Assert.Throws<InvalidOperationException>(() => result.Unwrap());
        Assert.Throws<InvalidOperationException>(() => result.Expect("expected ok"));
    }

    [Fact]
    public void ActionMatch_InvokesMatchingBranch()
    {
        string captured = string.Empty;
        Result.Ok<int, string>(7).Match(v => captured = $"ok:{v}", e => captured = $"err:{e}");
        Assert.Equal("ok:7", captured);

        Result.Err<int, string>("fail").Match(v => captured = $"ok:{v}", e => captured = $"err:{e}");
        Assert.Equal("err:fail", captured);
    }

    [Fact]
    public void DefaultUninitializedResult_ThrowsOnOperation()
    {
        Result<int, string> uninitialized = default;

        Assert.True(uninitialized.IsUninitialized);
        Assert.False(uninitialized.IsOk);
        Assert.False(uninitialized.IsErr);
        Assert.Throws<InvalidOperationException>(() => uninitialized.Unwrap());
        Assert.Throws<InvalidOperationException>(() => uninitialized.Expect("msg"));
        Assert.Throws<InvalidOperationException>(() => uninitialized.UnwrapErr());
        Assert.Throws<InvalidOperationException>(() => uninitialized.ExpectErr("msg"));
        Assert.Throws<InvalidOperationException>(() => uninitialized.UnwrapOr(1));
        Assert.Throws<InvalidOperationException>(() => uninitialized.UnwrapOrElse(_ => 1));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Map(x => x));
        Assert.Throws<InvalidOperationException>(() => uninitialized.MapErr(e => e));
        Assert.Throws<InvalidOperationException>(() => uninitialized.AndThen(Result.Ok<int, string>));
        Assert.Throws<InvalidOperationException>(() => uninitialized.OrElse(Result.Err<int, string>));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Match(_ => 1, _ => 2));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Match(_ => { }, _ => { }));
        Assert.Throws<InvalidOperationException>(() => uninitialized.OkOption());
        Assert.Throws<InvalidOperationException>(() => uninitialized.ErrOption());
    }

    [Fact]
    public void Try_CapturesExceptionsAsErr()
    {
        Result<int, Exception> ok = Result.Try(() => 7);
        Assert.Equal(7, ok.Unwrap());

        Result<int, Exception> err = Result.Try<int>(() => throw new FormatException("nope"));
        Assert.True(err.IsErr);
        Assert.IsType<FormatException>(err.UnwrapErr());
    }

    [Fact]
    public void Equality_DistinguishesStatesAndValues()
    {
        Assert.Equal(Result.Ok<int, int>(1), Result.Ok<int, int>(1));
        Assert.Equal(Result.Err<int, int>(2), Result.Err<int, int>(2));
        Assert.NotEqual(Result.Ok<int, int>(1), Result.Err<int, int>(1));
        Assert.NotEqual(Result.Ok<int, int>(0), default);
        Assert.Equal(default(Result<int, int>), default);

        Assert.True(Result.Ok<int, int>(1) == Result.Ok<int, int>(1));
        Assert.True(Result.Ok<int, int>(1) != Result.Err<int, int>(1));
        Assert.True(Result.Ok<int, int>(1).Equals((object)Result.Ok<int, int>(1)));
        Assert.False(Result.Ok<int, int>(1).Equals("not a result"));

        Assert.Equal(Result.Ok<int, int>(1).GetHashCode(), Result.Ok<int, int>(1).GetHashCode());
        Assert.Equal(Result.Err<int, int>(2).GetHashCode(), Result.Err<int, int>(2).GetHashCode());
        Assert.Equal(0, default(Result<int, int>).GetHashCode());

        Assert.Equal("Ok(1)", Result.Ok<int, int>(1).ToString());
        Assert.Equal("Err(2)", Result.Err<int, int>(2).ToString());
        Assert.Equal("Uninitialized", default(Result<int, int>).ToString());
    }
}
