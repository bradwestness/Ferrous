using System.Linq.Expressions;
using Ferrous.Results;
using Microsoft.EntityFrameworkCore;

namespace Ferrous.EntityFrameworkCore;

/// <summary>
/// <see cref="Result{T, TError}"/>- and <see cref="Option{T}"/>-returning async EF Core query helpers
/// that eliminate <see langword="null"/> returns and <see cref="InvalidOperationException"/> throws.
/// </summary>
public static class FerrousQueryableExtensions
{
    /// <summary>
    /// Asynchronously returns the first element of <paramref name="source"/> wrapped in
    /// <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if the sequence is empty.
    /// Works accurately for both reference types and value types.
    /// </summary>
    public static async Task<Option<T>> FirstOrOptionAsync<T>(
        this IQueryable<T> source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        List<T> items = await source.Take(1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return items.Count > 0 ? Option.Some(items[0]) : Option.None<T>();
    }

    /// <summary>
    /// Asynchronously returns the first element of <paramref name="source"/> matching <paramref name="predicate"/>
    /// wrapped in <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if no match exists.
    /// </summary>
    public static Task<Option<T>> FirstOrOptionAsync<T>(
        this IQueryable<T> source,
        Expression<Func<T, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Where(predicate).FirstOrOptionAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously returns the first element of <paramref name="source"/> as <c>Ok</c>,
    /// or invokes <paramref name="notFoundError"/> to produce <c>Err</c> when empty.
    /// </summary>
    public static async Task<Result<T, TError>> FirstOrErrAsync<T, TError>(
        this IQueryable<T> source,
        Func<TError> notFoundError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(notFoundError);
        Option<T> opt = await source.FirstOrOptionAsync(cancellationToken).ConfigureAwait(false);
        return opt.OkOrElse(notFoundError);
    }

    /// <summary>
    /// Asynchronously returns the first element of <paramref name="source"/> matching <paramref name="predicate"/>
    /// as <c>Ok</c>, or invokes <paramref name="notFoundError"/> to produce <c>Err</c> when no match exists.
    /// </summary>
    public static Task<Result<T, TError>> FirstOrErrAsync<T, TError>(
        this IQueryable<T> source,
        Expression<Func<T, bool>> predicate,
        Func<TError> notFoundError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(notFoundError);
        return source.Where(predicate).FirstOrErrAsync(notFoundError, cancellationToken);
    }

    /// <summary>
    /// Asynchronously returns the single element of <paramref name="source"/> wrapped in
    /// <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if the sequence is empty.
    /// Throws <see cref="InvalidOperationException"/> if more than one element exists; use
    /// <see cref="SingleOrErrAsync{T, TError}(IQueryable{T}, Func{TError}, Func{TError}, CancellationToken)"/>
    /// to handle duplicates without exceptions.
    /// </summary>
    public static async Task<Option<T>> SingleOrOptionAsync<T>(
        this IQueryable<T> source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        List<T> items = await source.Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
        return items.Count switch
        {
            0 => Option.None<T>(),
            1 => Option.Some(items[0]),
            _ => throw new InvalidOperationException("Sequence contains more than one element."),
        };
    }

    /// <summary>
    /// Asynchronously returns the single element of <paramref name="source"/> matching <paramref name="predicate"/>
    /// wrapped in <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if no match exists.
    /// </summary>
    public static Task<Option<T>> SingleOrOptionAsync<T>(
        this IQueryable<T> source,
        Expression<Func<T, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        return source.Where(predicate).SingleOrOptionAsync(cancellationToken);
    }

    /// <summary>
    /// Asynchronously returns the single element of <paramref name="source"/> as <c>Ok</c>,
    /// invokes <paramref name="notFoundError"/> when empty, or invokes <paramref name="multipleFoundError"/>
    /// when more than one element exists.
    /// </summary>
    public static async Task<Result<T, TError>> SingleOrErrAsync<T, TError>(
        this IQueryable<T> source,
        Func<TError> notFoundError,
        Func<TError> multipleFoundError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(notFoundError);
        ArgumentNullException.ThrowIfNull(multipleFoundError);

        List<T> items = await source.Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
        return items.Count switch
        {
            0 => Result.Err<T, TError>(notFoundError()),
            1 => Result.Ok<T, TError>(items[0]),
            _ => Result.Err<T, TError>(multipleFoundError()),
        };
    }

    /// <summary>
    /// Asynchronously returns the single element of <paramref name="source"/> matching <paramref name="predicate"/>
    /// as <c>Ok</c>, invokes <paramref name="notFoundError"/> when empty, or invokes
    /// <paramref name="multipleFoundError"/> when more than one match exists.
    /// </summary>
    public static Task<Result<T, TError>> SingleOrErrAsync<T, TError>(
        this IQueryable<T> source,
        Expression<Func<T, bool>> predicate,
        Func<TError> notFoundError,
        Func<TError> multipleFoundError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(notFoundError);
        ArgumentNullException.ThrowIfNull(multipleFoundError);
        return source.Where(predicate).SingleOrErrAsync(notFoundError, multipleFoundError, cancellationToken);
    }
}
