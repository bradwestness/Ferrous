using System.Globalization;
using Ferrous.AspNetCore;
using Ferrous.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Ferrous.AspNetCore.Tests;

[Newtype(typeof(int))]
public readonly partial struct TrackId;

public sealed class AspNetCoreIntegrationTests
{
    [Fact]
    public void ResultToHttpResultOkReturns200WithPayload()
    {
        Result<string, string> res = Result.Ok<string, string>("hello");
        IResult http = res.ToHttpResult();

        Ok<string> ok = Assert.IsType<Ok<string>>(http);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);
        Assert.Equal("hello", ok.Value);
    }

    [Fact]
    public void ResultToHttpResultErrReturnsProblemDetails()
    {
        Result<string, string> res = Result.Err<string, string>("invalid input");
        IResult http = res.ToHttpResult(StatusCodes.Status422UnprocessableEntity, "Validation Failed");

        ProblemHttpResult problem = Assert.IsType<ProblemHttpResult>(http);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("Validation Failed", problem.ProblemDetails.Title);
        Assert.Equal("invalid input", problem.ProblemDetails.Detail);
    }

    [Fact]
    public void ResultToHttpResultWithContextErrorIncludesErrorChain()
    {
        Result<int, ContextError> res = Result.Err<int, string>("disk full")
            .WithContext("failed to save order")
            .WithContext("checkout aborted");

        IResult http = res.ToHttpResult(StatusCodes.Status500InternalServerError);

        ProblemHttpResult problem = Assert.IsType<ProblemHttpResult>(http);
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Equal("checkout aborted", problem.ProblemDetails.Title);
        Assert.Equal("checkout aborted: failed to save order: disk full", problem.ProblemDetails.Detail);
        Assert.True(problem.ProblemDetails.Extensions.TryGetValue("errorChain", out object? chainObj));
        string[] chain = Assert.IsType<string[]>(chainObj);
        Assert.Equal(["checkout aborted", "failed to save order", "disk full"], chain);
    }

    [Fact]
    public void ResultToHttpResultWithCustomMappersWorks()
    {
        Result<int, string> err = Result.Err<int, string>("missing");
        IResult mappedErr = err.ToHttpResult(e => TypedResults.NotFound(e));
        NotFound<string> notFound = Assert.IsType<NotFound<string>>(mappedErr);
        Assert.Equal("missing", notFound.Value);

        Result<int, string> ok = Result.Ok<int, string>(42);
        IResult mappedOk = ok.ToHttpResult(v => TypedResults.Created($"/items/{v}", v), _ => TypedResults.BadRequest());
        Created<int> created = Assert.IsType<Created<int>>(mappedOk);
        Assert.Equal("/items/42", created.Location);
        Assert.Equal(42, created.Value);
    }

    [Fact]
    public void ResultToProblemResultUsesSelectors()
    {
        Result<int, string> res = Result.Err<int, string>("conflict");
        IResult http = res.ToProblemResult(
            err => err == "conflict" ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
            err => $"Error: {err}");

        ProblemHttpResult problem = Assert.IsType<ProblemHttpResult>(http);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal("Error: conflict", problem.ProblemDetails.Title);
        Assert.Equal("conflict", problem.ProblemDetails.Detail);
    }

    [Fact]
    public void OptionToHttpResultMapsSomeAndNone()
    {
        IResult some = Option.Some("item").ToHttpResult();
        Ok<string> ok = Assert.IsType<Ok<string>>(some);
        Assert.Equal("item", ok.Value);

        IResult none = Option.None<string>().ToHttpResult();
        Assert.IsType<NotFound>(none);

        IResult noneWithDetail = Option.None<string>().ToHttpResult("Track 99 was not found.");
        ProblemHttpResult problem = Assert.IsType<ProblemHttpResult>(noneWithDetail);
        Assert.Equal(StatusCodes.Status404NotFound, problem.StatusCode);
        Assert.Equal("Track 99 was not found.", problem.ProblemDetails.Detail);
    }

    [Fact]
    public async Task EndpointFilterUnwrapsResultOptionAndPassThrough()
    {
        var filter = new FerrousResultEndpointFilter(StatusCodes.Status422UnprocessableEntity);
        var ctx = new DefaultEndpointFilterInvocationContext(new DefaultHttpContext());

        object? okRes = await filter.InvokeAsync(ctx, _ => ValueTask.FromResult<object?>(Result.Ok<string, string>("ok")));
        Ok<object?> ok = Assert.IsType<Ok<object?>>(okRes);
        Assert.Equal("ok", ok.Value);

        object? errRes = await filter.InvokeAsync(ctx, _ => ValueTask.FromResult<object?>(Result.Err<string, string>("bad")));
        ProblemHttpResult err = Assert.IsType<ProblemHttpResult>(errRes);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, err.StatusCode);
        Assert.Equal("bad", err.ProblemDetails.Detail);

        object? someRes = await filter.InvokeAsync(ctx, _ => ValueTask.FromResult<object?>(Option.Some(7)));
        Ok<object?> some = Assert.IsType<Ok<object?>>(someRes);
        Assert.Equal(7, some.Value);

        object? noneRes = await filter.InvokeAsync(ctx, _ => ValueTask.FromResult<object?>(Option.None<int>()));
        Assert.IsType<NotFound>(noneRes);

        object? passthrough = await filter.InvokeAsync(ctx, _ => ValueTask.FromResult<object?>("plain"));
        Assert.Equal("plain", passthrough);
    }

    [Fact]
    public void WithFerrousResultsRegistersOnEndpointsAndGroups()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        using WebApplication app = builder.Build();

        RouteHandlerBuilder endpoint = app.MapGet("/health", () => Result.Ok<string, string>("ok"))
            .WithFerrousResults();
        RouteGroupBuilder group = app.MapGroup("/api")
            .WithFerrousResults(StatusCodes.Status422UnprocessableEntity);

        Assert.NotNull(endpoint);
        Assert.NotNull(group);
    }

    [Fact]
    public void NewtypeSupportsIParsableForMinimalApiRouteBinding()
    {
        bool parsed = TrackId.TryParse("123", CultureInfo.InvariantCulture, out TrackId id);
        Assert.True(parsed);
        Assert.Equal(123, id.Value);

        bool failed = TrackId.TryParse("not-an-int", CultureInfo.InvariantCulture, out _);
        Assert.False(failed);
    }
}
