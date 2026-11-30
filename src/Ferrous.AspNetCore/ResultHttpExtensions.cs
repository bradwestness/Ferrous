using Ferrous.Results;
using Microsoft.AspNetCore.Http;

namespace Ferrous.AspNetCore;

/// <summary>
/// Extension methods that map <see cref="Result{T, TError}"/> and <see cref="Option{T}"/> values
/// to ASP.NET Core Minimal API <see cref="IResult"/> responses (including RFC 7807 <c>ProblemDetails</c>).
/// </summary>
public static class ResultHttpExtensions
{
    /// <summary>
    /// Converts a <see cref="Result{T, TError}"/> into <c>200 OK</c> on <c>Ok</c>, or an RFC 7807
    /// <c>ProblemDetails</c> response with <paramref name="errorStatusCode"/> on <c>Err</c>.
    /// </summary>
    /// <typeparam name="T">The success payload type.</typeparam>
    /// <typeparam name="TError">The error value type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="errorStatusCode">The HTTP status code used when <paramref name="result"/> is <c>Err</c>. Defaults to <c>400 Bad Request</c>.</param>
    /// <param name="errorTitle">Optional problem title override for <c>Err</c> responses.</param>
    /// <returns>An ASP.NET Core <see cref="IResult"/>.</returns>
    public static IResult ToHttpResult<T, TError>(
        this Result<T, TError> result,
        int errorStatusCode = StatusCodes.Status400BadRequest,
        string? errorTitle = null)
    {
        return result.Match<IResult>(
            ok => TypedResults.Ok(ok),
            err => CreateProblemResult(err, errorStatusCode, errorTitle));
    }

    /// <summary>
    /// Converts a <see cref="Result{T, TError}"/> into <c>200 OK</c> on <c>Ok</c>, or delegates
    /// error formatting to <paramref name="onError"/> on <c>Err</c>.
    /// </summary>
    public static IResult ToHttpResult<T, TError>(
        this Result<T, TError> result,
        Func<TError, IResult> onError)
    {
        ArgumentNullException.ThrowIfNull(onError);
        return result.Match<IResult>(
            ok => TypedResults.Ok(ok),
            onError);
    }

    /// <summary>
    /// Converts a <see cref="Result{T, TError}"/> into an <see cref="IResult"/> using explicit
    /// <paramref name="onOk"/> and <paramref name="onError"/> mappers.
    /// </summary>
    public static IResult ToHttpResult<T, TError>(
        this Result<T, TError> result,
        Func<T, IResult> onOk,
        Func<TError, IResult> onError)
    {
        ArgumentNullException.ThrowIfNull(onOk);
        ArgumentNullException.ThrowIfNull(onError);
        return result.Match(onOk, onError);
    }

    /// <summary>
    /// Converts a <see cref="Result{T, TError}"/> into <c>200 OK</c> on <c>Ok</c>, or an RFC 7807
    /// <c>ProblemDetails</c> response whose HTTP status code (and optional title) is derived from the error.
    /// </summary>
    public static IResult ToProblemResult<T, TError>(
        this Result<T, TError> result,
        Func<TError, int> statusCodeSelector,
        Func<TError, string>? titleSelector = null)
    {
        ArgumentNullException.ThrowIfNull(statusCodeSelector);
        return result.Match<IResult>(
            ok => TypedResults.Ok(ok),
            err => CreateProblemResult(err, statusCodeSelector(err), titleSelector?.Invoke(err)));
    }

    /// <summary>
    /// Converts an <see cref="Option{T}"/> into <c>200 OK</c> on <c>Some</c>, or <c>404 Not Found</c> on <c>None</c>.
    /// When <paramref name="notFoundDetail"/> is supplied, <c>None</c> returns an RFC 7807 <c>404 ProblemDetails</c> payload.
    /// </summary>
    public static IResult ToHttpResult<T>(this Option<T> option, string? notFoundDetail = null)
    {
        return option.Match<IResult>(
            some => TypedResults.Ok(some),
            () => notFoundDetail is null
                ? TypedResults.NotFound()
                : TypedResults.Problem(
                    detail: notFoundDetail,
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Not Found"));
    }

    /// <summary>
    /// Builds an RFC 7807 <c>ProblemDetails</c> <see cref="IResult"/> from an error object,
    /// preserving <see cref="ContextError"/> causal chains in the <c>errorChain</c> extension property.
    /// </summary>
    internal static IResult CreateProblemResult(
        object? error,
        int statusCode = StatusCodes.Status400BadRequest,
        string? title = null)
    {
        if (error is ContextError ctx)
        {
            var extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["errorChain"] = ctx.Chain().ToArray(),
            };

            return TypedResults.Problem(
                detail: ctx.FormatChain(),
                statusCode: statusCode,
                title: title ?? ctx.Message,
                extensions: extensions);
        }

        string detail = error?.ToString() ?? "An error occurred.";
        return TypedResults.Problem(
            detail: detail,
            statusCode: statusCode,
            title: title ?? "Request Failed");
    }
}
