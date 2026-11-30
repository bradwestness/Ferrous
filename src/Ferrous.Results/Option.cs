#pragma warning disable FE0406 // Tagged _isSome invariant guarantees _value initialization
using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Results;

/// <summary>
/// Represents an optional value: every <see cref="Option{T}"/> is either <c>Some</c> containing a value,
/// or <c>None</c> containing no value. Equivalent to Rust's <c>Option&lt;T&gt;</c>.
/// </summary>
/// <typeparam name="T">The type of the contained value.</typeparam>
[MustUse("An Option<T> should be inspected or matched rather than silently discarded.")]
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Matches Rust's Option<T> type name.")]
public readonly struct Option<T> : IEquatable<Option<T>>, IOptionValue
{
    private readonly T? _value;
    private readonly bool _isSome;

    private Option(T value)
    {
        _value = value;
        _isSome = true;
    }

    /// <summary>
    /// Gets an <see cref="Option{T}"/> representing the absence of a value.
    /// </summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Idiomatic factory member for Option<T>.")]
    public static Option<T> None => default;

    /// <summary>
    /// Gets a value indicating whether this option contains a value.
    /// </summary>
    public bool IsSome => _isSome;

    /// <summary>
    /// Gets a value indicating whether this option does not contain a value.
    /// </summary>
    public bool IsNone => !_isSome;

    /// <summary>
    /// Creates an <see cref="Option{T}"/> containing <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The value to wrap.</param>
    /// <returns>An <see cref="Option{T}"/> in the <c>Some</c> state.</returns>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Idiomatic factory member for Option<T>.")]
    public static Option<T> Some(T value) => new(value);

    /// <summary>
    /// Attempts to retrieve the contained value without throwing.
    /// </summary>
    /// <param name="value">When this method returns <see langword="true"/>, contains the wrapped value.</param>
    /// <returns><see langword="true"/> if this option is <c>Some</c>; otherwise <see langword="false"/>.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (_isSome)
        {
            value = _value!;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Returns the contained value, throwing <see cref="InvalidOperationException"/> if <c>None</c>.
    /// </summary>
    public T Unwrap()
        => _isSome ? _value! : throw new InvalidOperationException("Called Unwrap() on an Option.None value.");

    /// <summary>
    /// Returns the contained value, throwing <see cref="InvalidOperationException"/> with <paramref name="message"/> if <c>None</c>.
    /// </summary>
    public T Expect(string message)
        => _isSome ? _value! : throw new InvalidOperationException(message);

    /// <summary>
    /// Returns the contained value or <paramref name="defaultValue"/> if <c>None</c>.
    /// </summary>
    public T UnwrapOr(T defaultValue) => _isSome ? _value! : defaultValue;

    /// <summary>
    /// Returns the contained value or computes a fallback via <paramref name="fallback"/> if <c>None</c>.
    /// </summary>
    public T UnwrapOrElse(Func<T> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return _isSome ? _value! : fallback();
    }

    /// <summary>
    /// Maps an <see cref="Option{T}"/> to <see cref="Option{TResult}"/> by applying <paramref name="selector"/> if <c>Some</c>.
    /// </summary>
    public Option<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return _isSome ? Option<TResult>.Some(selector(_value!)) : Option<TResult>.None;
    }

    /// <summary>
    /// Chains another option-producing operation if <c>Some</c>; otherwise propagates <c>None</c>.
    /// </summary>
    public Option<TResult> AndThen<TResult>(Func<T, Option<TResult>> binder)
    {
        ArgumentNullException.ThrowIfNull(binder);
        return _isSome ? binder(_value!) : Option<TResult>.None;
    }

    /// <summary>
    /// Returns <c>None</c> if the option is <c>None</c> or if <paramref name="predicate"/> returns <see langword="false"/>.
    /// </summary>
    public Option<T> Filter(Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _isSome && predicate(_value!) ? this : None;
    }

    /// <summary>
    /// Exhaustively matches both <c>Some</c> and <c>None</c> branches, returning a value.
    /// </summary>
    public TResult Match<TResult>(Func<T, TResult> onSome, Func<TResult> onNone)
    {
        ArgumentNullException.ThrowIfNull(onSome);
        ArgumentNullException.ThrowIfNull(onNone);
        return _isSome ? onSome(_value!) : onNone();
    }

    /// <summary>
    /// Exhaustively matches both <c>Some</c> and <c>None</c> branches for side effects.
    /// </summary>
    public void Match(Action<T> onSome, Action onNone)
    {
        ArgumentNullException.ThrowIfNull(onSome);
        ArgumentNullException.ThrowIfNull(onNone);

        if (_isSome)
        {
            onSome(_value!);
        }
        else
        {
            onNone();
        }
    }

    /// <summary>
    /// Transforms this <see cref="Option{T}"/> into a <see cref="Result{T, TError}"/>,
    /// mapping <c>Some(v)</c> to <c>Ok(v)</c> and <c>None</c> to <c>Err(error)</c>.
    /// </summary>
    public Result<T, TError> OkOr<TError>(TError error)
        => _isSome ? Result<T, TError>.Ok(_value!) : Result<T, TError>.Err(error);

    /// <summary>
    /// Transforms this <see cref="Option{T}"/> into a <see cref="Result{T, TError}"/>,
    /// lazily computing the error when <c>None</c>.
    /// </summary>
    public Result<T, TError> OkOrElse<TError>(Func<TError> errorFactory)
    {
        ArgumentNullException.ThrowIfNull(errorFactory);
        return _isSome ? Result<T, TError>.Ok(_value!) : Result<T, TError>.Err(errorFactory());
    }

    /// <inheritdoc />
    public bool Equals(Option<T> other)
        => _isSome == other._isSome &&
        (!_isSome || EqualityComparer<T>.Default.Equals(_value, other._value));

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Option<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
        => _isSome ? HashCode.Combine(true, _value) : 0;

    /// <inheritdoc />
    public override string ToString()
        => _isSome ? $"Some({_value})" : "None";

    object? IOptionValue.GetSomeValue() => _isSome ? _value : null;

    /// <summary>
    /// Determines whether two <see cref="Option{T}"/> instances are equal.
    /// </summary>
    public static bool operator ==(Option<T> left, Option<T> right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="Option{T}"/> instances are not equal.
    /// </summary>
    public static bool operator !=(Option<T> left, Option<T> right) => !left.Equals(right);
}

/// <summary>
/// Convenience factory methods for creating <see cref="Option{T}"/> instances with type inference.
/// </summary>
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Matches Rust's Option type name.")]
public static class Option
{
    /// <summary>
    /// Wraps <paramref name="value"/> in <see cref="Option{T}.Some"/>.
    /// </summary>
    public static Option<T> Some<T>(T value) => Option<T>.Some(value);

    /// <summary>
    /// Returns <see cref="Option{T}.None"/>.
    /// </summary>
    public static Option<T> None<T>() => Option<T>.None;

    /// <summary>
    /// Converts a nullable reference into <c>Some(value)</c> when non-null, or <c>None</c> when <see langword="null"/>.
    /// </summary>
    public static Option<T> FromNullable<T>(T? value) where T : class
        => value is not null ? Option<T>.Some(value) : Option<T>.None;

    /// <summary>
    /// Converts a <see cref="Nullable{T}"/> into <c>Some(value)</c> when it has a value, or <c>None</c> otherwise.
    /// </summary>
    public static Option<T> FromNullable<T>(T? value) where T : struct
        => value.HasValue ? Option<T>.Some(value.Value) : Option<T>.None;
}
