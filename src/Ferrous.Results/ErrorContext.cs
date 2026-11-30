using System.Text;

namespace Ferrous.Results;

/// <summary>
/// A chained, <c>anyhow</c>-style error carrying a human-readable context message and an optional
/// inner cause chain for structured error propagation across layers.
/// </summary>
public sealed class ContextError
{
    /// <summary>
    /// Initializes a new <see cref="ContextError"/> with a message and optional inner cause.
    /// </summary>
    /// <param name="message">The contextual error message.</param>
    /// <param name="cause">The optional underlying <see cref="ContextError"/> cause.</param>
    /// <param name="sourceError">The optional original typed error value.</param>
    public ContextError(string message, ContextError? cause = null, object? sourceError = null)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        Cause = cause;
        SourceError = sourceError;
    }

    /// <summary>Gets the context message at this layer.</summary>
    public string Message { get; }

    /// <summary>Gets the underlying cause error, if any.</summary>
    public ContextError? Cause { get; }

    /// <summary>Gets the original typed error value at the root of this error, if any.</summary>
    public object? SourceError { get; }

    /// <summary>Enumerates all messages in the error chain from outermost context to root cause.</summary>
    public IEnumerable<string> Chain()
    {
        for (ContextError? cur = this; cur is not null; cur = cur.Cause)
        {
            yield return cur.Message;
        }
    }

    /// <summary>Formats the full error chain as a single readable string (e.g., <c>outer: inner: root</c>).</summary>
    public string FormatChain()
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (string msg in Chain())
        {
            if (!first)
            {
                sb.Append(": ");
            }

            sb.Append(msg);
            first = false;
        }

        return sb.ToString();
    }

    /// <inheritdoc />
    public override string ToString() => FormatChain();
}

/// <summary>
/// <c>anyhow::Context</c>-inspired extension methods for attaching contextual error messages
/// to <see cref="Result{T, TError}"/> values with zero allocation on the <c>Ok</c> path.
/// </summary>
public static class ErrorContextExtensions
{
    /// <summary>
    /// Wraps an <c>Err</c> value in a <see cref="ContextError"/> carrying <paramref name="context"/>.
    /// Allocates nothing when the result is <c>Ok</c>.
    /// </summary>
    public static Result<T, ContextError> WithContext<T, TError>(this Result<T, TError> result, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return result.MapErr(err =>
        {
            ContextError cause = err is ContextError existing
                ? existing
                : new ContextError(err?.ToString() ?? "Unknown error", sourceError: err);
            return new ContextError(context, cause, cause.SourceError);
        });
    }

    /// <summary>
    /// Lazily evaluates <paramref name="contextFactory"/> only when <paramref name="result"/> is <c>Err</c>,
    /// wrapping the error in a <see cref="ContextError"/>. Allocates nothing on the <c>Ok</c> path.
    /// </summary>
    public static Result<T, ContextError> WithContext<T, TError>(this Result<T, TError> result, Func<string> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        return result.MapErr(err =>
        {
            ContextError cause = err is ContextError existing
                ? existing
                : new ContextError(err?.ToString() ?? "Unknown error", sourceError: err);
            return new ContextError(contextFactory(), cause, cause.SourceError);
        });
    }

    /// <summary>
    /// Asynchronously attaches <paramref name="context"/> if the awaited <see cref="Result{T, TError}"/> is <c>Err</c>.
    /// </summary>
    public static async Task<Result<T, ContextError>> WithContextAsync<T, TError>(
        this Task<Result<T, TError>> resultTask,
        string context)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(context);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.WithContext(context);
    }

    /// <summary>
    /// Asynchronously attaches <paramref name="context"/> if the awaited <see cref="ValueTask{TResult}"/> is <c>Err</c>.
    /// </summary>
    public static async ValueTask<Result<T, ContextError>> WithContextAsync<T, TError>(
        this ValueTask<Result<T, TError>> resultTask,
        string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.WithContext(context);
    }
}
