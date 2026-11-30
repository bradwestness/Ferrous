#pragma warning disable FE0406 // Generic default! fallback for uninitialized out/select slots guarded by IsOk/IsSome
namespace Ferrous.Results;

/// <summary>
/// Async and LINQ query comprehension combinators for <see cref="Result{T, TError}"/> and <see cref="Option{T}"/>.
/// </summary>
public static class ResultExtensions
{
    /// <summary>
    /// LINQ <c>select</c> projection for <see cref="Result{T, TError}"/>.
    /// </summary>
    public static Result<TResult, TError> Select<T, TError, TResult>(
        this Result<T, TError> result,
        Func<T, TResult> selector) => result.Map(selector);

    /// <summary>
    /// LINQ <c>from ... from ... select</c> monadic bind for <see cref="Result{T, TError}"/>,
    /// enabling ergonomic <c>?</c>-style error propagation chains.
    /// </summary>
    public static Result<TResult, TError> SelectMany<T, TError, TIntermediate, TResult>(
        this Result<T, TError> result,
        Func<T, Result<TIntermediate, TError>> binder,
        Func<T, TIntermediate, TResult> projector)
    {
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(projector);

        return result.AndThen(v => binder(v).Map(i => projector(v, i)));
    }

    /// <summary>
    /// LINQ <c>select</c> projection for <see cref="Option{T}"/>.
    /// </summary>
    public static Option<TResult> Select<T, TResult>(
        this Option<T> option,
        Func<T, TResult> selector) => option.Map(selector);

    /// <summary>
    /// LINQ <c>from ... from ... select</c> monadic bind for <see cref="Option{T}"/>.
    /// </summary>
    public static Option<TResult> SelectMany<T, TIntermediate, TResult>(
        this Option<T> option,
        Func<T, Option<TIntermediate>> binder,
        Func<T, TIntermediate, TResult> projector)
    {
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(projector);

        return option.AndThen(v => binder(v).Map(i => projector(v, i)));
    }

    /// <summary>
    /// Asynchronously maps the <c>Ok</c> value of a <see cref="Task{TResult}"/> producing a <see cref="Result{T, TError}"/>.
    /// </summary>
    public static async Task<Result<TResult, TError>> MapAsync<T, TError, TResult>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task<TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(selector);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetOk(out T? value)
            ? Result<TResult, TError>.Ok(await selector(value).ConfigureAwait(false))
            : Result<TResult, TError>.Err(result.Match(static _ => default!, static e => e));
    }

    /// <summary>
    /// Asynchronously chains another <see cref="Result{T, TError}"/>-producing operation when <c>Ok</c>.
    /// </summary>
    public static async Task<Result<TResult, TError>> AndThenAsync<T, TError, TResult>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task<Result<TResult, TError>>> binder)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(binder);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetOk(out T? value)
            ? await binder(value).ConfigureAwait(false)
            : Result<TResult, TError>.Err(result.Match(static _ => default!, static e => e));
    }

    /// <summary>
    /// Asynchronously recovers from an <c>Err</c> result.
    /// </summary>
    public static async Task<Result<T, TNewError>> OrElseAsync<T, TError, TNewError>(
        this Task<Result<T, TError>> resultTask,
        Func<TError, Task<Result<T, TNewError>>> recovery)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(recovery);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetErr(out TError? error)
            ? await recovery(error).ConfigureAwait(false)
            : Result<T, TNewError>.Ok(result.Match(static v => v, static _ => default!));
    }

    /// <summary>
    /// Asynchronously matches both <c>Ok</c> and <c>Err</c> branches of a <see cref="Task{TResult}"/>.
    /// </summary>
    public static async Task<TResult> MatchAsync<T, TError, TResult>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task<TResult>> onOk,
        Func<TError, Task<TResult>> onErr)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(onOk);
        ArgumentNullException.ThrowIfNull(onErr);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetOk(out T? value)
            ? await onOk(value).ConfigureAwait(false)
            : await onErr(result.Match(static _ => default!, static e => e)).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously maps the <c>Ok</c> value of a <see cref="ValueTask{TResult}"/> producing a <see cref="Result{T, TError}"/>.
    /// </summary>
    public static async ValueTask<Result<TResult, TError>> MapAsync<T, TError, TResult>(
        this ValueTask<Result<T, TError>> resultTask,
        Func<T, ValueTask<TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetOk(out T? value)
            ? Result<TResult, TError>.Ok(await selector(value).ConfigureAwait(false))
            : Result<TResult, TError>.Err(result.Match(static _ => default!, static e => e));
    }

    /// <summary>
    /// Asynchronously chains another <see cref="Result{T, TError}"/>-producing <see cref="ValueTask{TResult}"/> when <c>Ok</c>.
    /// </summary>
    public static async ValueTask<Result<TResult, TError>> AndThenAsync<T, TError, TResult>(
        this ValueTask<Result<T, TError>> resultTask,
        Func<T, ValueTask<Result<TResult, TError>>> binder)
    {
        ArgumentNullException.ThrowIfNull(binder);

        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.TryGetOk(out T? value)
            ? await binder(value).ConfigureAwait(false)
            : Result<TResult, TError>.Err(result.Match(static _ => default!, static e => e));
    }
}
