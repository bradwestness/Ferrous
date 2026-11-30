namespace Ferrous.Results;

/// <summary>
/// Synchronous and asynchronous railway-oriented combinators (<c>BindAsync</c>, <c>MapAsync</c>,
/// <c>Ensure</c>, <c>Tap</c>, <c>Zip</c>) and LINQ query-comprehension operators (<c>Select</c>,
/// <c>SelectMany</c>) for <see cref="Result{T, TError}"/> and <see cref="Option{T}"/>.
/// </summary>
public static class ResultRailwayExtensions
{
    /// <summary>
    /// Validates an <c>Ok</c> value with <paramref name="predicate"/>; returns <c>Err(errorFactory())</c>
    /// when the predicate fails. Passes existing <c>Err</c> values through unchanged.
    /// </summary>
    public static Result<T, TError> Ensure<T, TError>(
        this Result<T, TError> result,
        Func<T, bool> predicate,
        Func<TError> errorFactory)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(errorFactory);

        return result.AndThen(value => predicate(value)
            ? Result.Ok<T, TError>(value)
            : Result.Err<T, TError>(errorFactory()));
    }

    /// <summary>Executes a side-effect <paramref name="action"/> when <paramref name="result"/> is <c>Ok</c> and returns it unchanged.</summary>
    public static Result<T, TError> Tap<T, TError>(this Result<T, TError> result, Action<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (result.TryGetOk(out T? value))
        {
            action(value);
        }

        return result;
    }

    /// <summary>Executes a side-effect <paramref name="action"/> when <paramref name="result"/> is <c>Err</c> and returns it unchanged.</summary>
    public static Result<T, TError> TapErr<T, TError>(this Result<T, TError> result, Action<TError> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (result.TryGetErr(out TError? error))
        {
            action(error);
        }

        return result;
    }

    /// <summary>Combines two <see cref="Result{T, TError}"/> values into a tuple when both are <c>Ok</c>, or returns the first <c>Err</c>.</summary>
    public static Result<(T1 First, T2 Second), TError> Zip<T1, T2, TError>(
        this Result<T1, TError> first,
        Result<T2, TError> second)
    {
        return first.AndThen(a => second.Map(b => (a, b)));
    }

    /// <summary>Executes a side-effect <paramref name="action"/> when <paramref name="option"/> is <c>Some</c> and returns it unchanged.</summary>
    public static Option<T> Tap<T>(this Option<T> option, Action<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (option.TryGetValue(out T? value))
        {
            action(value);
        }

        return option;
    }

    /// <summary>Combines two <see cref="Option{T}"/> values into a tuple when both are <c>Some</c>; otherwise <c>None</c>.</summary>
    public static Option<(T1 First, T2 Second)> Zip<T1, T2>(this Option<T1> first, Option<T2> second)
    {
        return first.AndThen(a => second.Map(b => (a, b)));
    }

    /// <summary>Asynchronously maps an <c>Ok</c> value to <typeparamref name="TOut"/>.</summary>
    public static async Task<Result<TOut, TError>> MapAsync<T, TOut, TError>(
        this Result<T, TError> result,
        Func<T, Task<TOut>> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        if (result.TryGetOk(out T? value))
        {
            return Result.Ok<TOut, TError>(await mapper(value).ConfigureAwait(false));
        }

        return result.Match(
            _ => throw new InvalidOperationException("Unreachable Ok state."),
            Result.Err<TOut, TError>);
    }

    /// <summary>Synchronously maps an <c>Ok</c> value inside a <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static async Task<Result<TOut, TError>> MapAsync<T, TOut, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, TOut> mapper)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(mapper);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.Map(mapper);
    }

    /// <summary>Asynchronously chains a fallible operation on an <c>Ok</c> value.</summary>
    public static async Task<Result<TOut, TError>> BindAsync<T, TOut, TError>(
        this Result<T, TError> result,
        Func<T, Task<Result<TOut, TError>>> binder)
    {
        ArgumentNullException.ThrowIfNull(binder);
        if (result.TryGetOk(out T? value))
        {
            return await binder(value).ConfigureAwait(false);
        }

        return result.Match(
            _ => throw new InvalidOperationException("Unreachable Ok state."),
            Result.Err<TOut, TError>);
    }

    /// <summary>Asynchronously chains a fallible operation onto a <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static async Task<Result<TOut, TError>> BindAsync<T, TOut, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task<Result<TOut, TError>>> binder)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(binder);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return await result.BindAsync(binder).ConfigureAwait(false);
    }

    /// <summary>Asynchronously transforms an <c>Err</c> value inside a <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static async Task<Result<T, TNewError>> MapErrAsync<T, TError, TNewError>(
        this Task<Result<T, TError>> resultTask,
        Func<TError, TNewError> mapper)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(mapper);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.MapErr(mapper);
    }

    /// <summary>Asynchronously validates an <c>Ok</c> value inside a <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static async Task<Result<T, TError>> EnsureAsync<T, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, bool> predicate,
        Func<TError> errorFactory)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        return result.Ensure(predicate, errorFactory);
    }

    /// <summary>Asynchronously executes a side-effect when the awaited result is <c>Ok</c>.</summary>
    public static async Task<Result<T, TError>> TapAsync<T, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task> action)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(action);
        Result<T, TError> result = await resultTask.ConfigureAwait(false);
        if (result.TryGetOk(out T? value))
        {
            await action(value).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Asynchronously maps a <c>Some</c> value inside a <see cref="Task{TResult}"/> of <see cref="Option{T}"/>.</summary>
    public static async Task<Option<TOut>> MapAsync<T, TOut>(
        this Task<Option<T>> optionTask,
        Func<T, Task<TOut>> mapper)
    {
        ArgumentNullException.ThrowIfNull(optionTask);
        ArgumentNullException.ThrowIfNull(mapper);
        Option<T> opt = await optionTask.ConfigureAwait(false);
        return opt.TryGetValue(out T? value)
            ? Option.Some(await mapper(value).ConfigureAwait(false))
            : Option.None<TOut>();
    }

    /// <summary>Asynchronously chains an <see cref="Option{T}"/>-returning operation onto a <see cref="Task{TResult}"/> of <see cref="Option{T}"/>.</summary>
    public static async Task<Option<TOut>> BindAsync<T, TOut>(
        this Task<Option<T>> optionTask,
        Func<T, Task<Option<TOut>>> binder)
    {
        ArgumentNullException.ThrowIfNull(optionTask);
        ArgumentNullException.ThrowIfNull(binder);
        Option<T> opt = await optionTask.ConfigureAwait(false);
        return opt.TryGetValue(out T? value)
            ? await binder(value).ConfigureAwait(false)
            : Option.None<TOut>();
    }

    /// <summary>LINQ <c>select</c> projection for <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static Task<Result<TOut, TError>> Select<T, TOut, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, TOut> selector) => resultTask.MapAsync(selector);

    /// <summary>LINQ <c>from ... from ... select</c> async short-circuiting comprehension for <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/>.</summary>
    public static async Task<Result<TOut, TError>> SelectMany<T, TMid, TOut, TError>(
        this Task<Result<T, TError>> resultTask,
        Func<T, Task<Result<TMid, TError>>> binder,
        Func<T, TMid, TOut> projector)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        ArgumentNullException.ThrowIfNull(binder);
        ArgumentNullException.ThrowIfNull(projector);

        Result<T, TError> first = await resultTask.ConfigureAwait(false);
        if (!first.TryGetOk(out T? a))
        {
            return first.Match(
                _ => throw new InvalidOperationException("Unreachable Ok state."),
                Result.Err<TOut, TError>);
        }

        Result<TMid, TError> second = await binder(a).ConfigureAwait(false);
        return second.Map(b => projector(a, b));
    }
}
