using Ferrous.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ferrous.AspNetCore;

/// <summary>
/// Minimal API <see cref="IEndpointFilter"/> that automatically unwraps <see cref="Result{T, TError}"/>
/// and <see cref="Option{T}"/> return values into HTTP <see cref="IResult"/> responses
/// (<c>200 OK</c>, <c>404 Not Found</c>, or RFC 7807 <c>ProblemDetails</c>).
/// </summary>
public sealed class FerrousResultEndpointFilter : IEndpointFilter
{
    private readonly int _defaultErrorStatusCode;

    /// <summary>
    /// Initializes a new <see cref="FerrousResultEndpointFilter"/>.
    /// </summary>
    /// <param name="defaultErrorStatusCode">
    /// The HTTP status code emitted when an endpoint returns <c>Result.Err</c>. Defaults to <c>400 Bad Request</c>.
    /// </param>
    public FerrousResultEndpointFilter(int defaultErrorStatusCode = StatusCodes.Status400BadRequest)
    {
        _defaultErrorStatusCode = defaultErrorStatusCode;
    }

    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        object? result = await next(context).ConfigureAwait(false);
        return UnwrapResult(result);
    }

    private object? UnwrapResult(object? value)
    {
        if (value is IResultValue resultValue)
        {
            return resultValue.IsOk
                ? TypedResults.Ok(resultValue.GetOkValue())
                : ResultHttpExtensions.CreateProblemResult(resultValue.GetErrValue(), _defaultErrorStatusCode);
        }

        if (value is IOptionValue optionValue)
        {
            return optionValue.IsSome
                ? TypedResults.Ok(optionValue.GetSomeValue())
                : TypedResults.NotFound();
        }

        return value;
    }
}

/// <summary>
/// Extension methods for registering <see cref="FerrousResultEndpointFilter"/> on Minimal API endpoints and route groups.
/// </summary>
public static class FerrousEndpointBuilderExtensions
{
    /// <summary>
    /// Adds <see cref="FerrousResultEndpointFilter"/> to this endpoint so <see cref="Result{T, TError}"/>
    /// and <see cref="Option{T}"/> return values are automatically mapped to HTTP responses.
    /// </summary>
    public static RouteHandlerBuilder WithFerrousResults(
        this RouteHandlerBuilder builder,
        int defaultErrorStatusCode = StatusCodes.Status400BadRequest)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new FerrousResultEndpointFilter(defaultErrorStatusCode));
    }

    /// <summary>
    /// Adds <see cref="FerrousResultEndpointFilter"/> to all endpoints in this route group.
    /// </summary>
    public static RouteGroupBuilder WithFerrousResults(
        this RouteGroupBuilder builder,
        int defaultErrorStatusCode = StatusCodes.Status400BadRequest)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddEndpointFilter(new FerrousResultEndpointFilter(defaultErrorStatusCode));
    }
}
