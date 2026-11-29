using System.Text.Json;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Results.Tests;

public sealed class ResultExtensionsAndJsonTests
{
    [Fact]
    public void LinqQueryComprehension_PropagatesOkAndShortCircuitsErr()
    {
        Result<int, string> sum =
            from a in Result.Ok<int, string>(10)
            from b in Result.Ok<int, string>(32)
            select a + b;
        Assert.Equal(42, sum.Unwrap());

        Result<int, string> failed =
            from a in Result.Ok<int, string>(10)
            from b in Result.Err<int, string>("boom")
            select a + b;
        Assert.Equal("boom", failed.UnwrapErr());

        Option<int> optSum =
            from a in Option.Some(20)
            from b in Option.Some(22)
            select a + b;
        Assert.Equal(42, optSum.Unwrap());

        Option<int> optNone =
            from a in Option.Some(20)
            from b in Option<int>.None
            select a + b;
        Assert.True(optNone.IsNone);
    }

    [Fact]
    public async Task AsyncCombinators_WorkForTaskAndValueTask()
    {
        Task<Result<int, string>> okTask = Task.FromResult(Result.Ok<int, string>(5));
        Result<int, string> mapped = await okTask
            .MapAsync(static x => Task.FromResult(x * 2))
            .AndThenAsync(static x => Task.FromResult(Result.Ok<int, string>(x + 1)));
        Assert.Equal(11, mapped.Unwrap());

        Task<Result<int, string>> errTask = Task.FromResult(Result.Err<int, string>("bad"));
        Result<int, int> recovered = await errTask
            .MapAsync(static x => Task.FromResult(x * 2))
            .AndThenAsync(static x => Task.FromResult(Result.Ok<int, string>(x)))
            .OrElseAsync(static e => Task.FromResult(Result.Ok<int, int>(e.Length)));
        Assert.Equal(3, recovered.Unwrap());

        string matchedOk = await Task.FromResult(Result.Ok<int, string>(7))
            .MatchAsync(static x => Task.FromResult($"ok:{x}"), static e => Task.FromResult($"err:{e}"));
        Assert.Equal("ok:7", matchedOk);

        string matchedErr = await Task.FromResult(Result.Err<int, string>("nope"))
            .MatchAsync(static x => Task.FromResult($"ok:{x}"), static e => Task.FromResult($"err:{e}"));
        Assert.Equal("err:nope", matchedErr);

        Result<int, string> vtOk = await new ValueTask<Result<int, string>>(Result.Ok<int, string>(4))
            .MapAsync(static x => new ValueTask<int>(x * 3))
            .AndThenAsync(static x => new ValueTask<Result<int, string>>(Result.Ok<int, string>(x + 2)));
        Assert.Equal(14, vtOk.Unwrap());
    }

    [Fact]
    public void SystemTextJsonConverters_RoundTripOptionAndResult()
    {
        var options = new JsonSerializerOptions
        {
            Converters =
            {
                new OptionJsonConverter<int>(),
                new ResultJsonConverter<int, string>(),
            },
        };

        string someJson = JsonSerializer.Serialize(Option.Some(42), options);
        Assert.Equal("42", someJson);
        Assert.Equal(Option.Some(42), JsonSerializer.Deserialize<Option<int>>(someJson, options));

        string noneJson = JsonSerializer.Serialize(Option<int>.None, options);
        Assert.Equal("null", noneJson);
        Assert.True(JsonSerializer.Deserialize<Option<int>>(noneJson, options).IsNone);

        string okJson = JsonSerializer.Serialize(Result.Ok<int, string>(99), options);
        Assert.Equal("{\"ok\":99}", okJson);
        Assert.Equal(Result.Ok<int, string>(99), JsonSerializer.Deserialize<Result<int, string>>(okJson, options));

        string errJson = JsonSerializer.Serialize(Result.Err<int, string>("fail"), options);
        Assert.Equal("{\"err\":\"fail\"}", errJson);
        Assert.Equal(Result.Err<int, string>("fail"), JsonSerializer.Deserialize<Result<int, string>>(errJson, options));

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Result<int, string>>("123", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Result<int, string>>("{\"other\":1}", options));
        Assert.Throws<InvalidOperationException>(() => JsonSerializer.Serialize(default(Result<int, string>), options));
    }
}
