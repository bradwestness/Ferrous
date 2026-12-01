#pragma warning disable FE0406 // Tagged _state invariant guarantees _ok/_err initialization
using System.Diagnostics.CodeAnalysis;

namespace Ferrous.Results;

/// <summary>
/// Represents either success (<c>Ok</c>) or failure (<c>Err</c>) without heap allocations or exceptions.
/// Equivalent to Rust's <c>Result&lt;T, E&gt;</c>.
/// </summary>
/// <typeparam name="T">The success value type.</typeparam>
/// <typeparam name="TError">The error value type.</typeparam>
[MustUse("A Result<T, TError> should be handled or matched rather than silently discarded.")]
public readonly struct Result<T, TError> : IEquatable<Result<T, TError>>, IResultValue
{
    private const byte StateUninitialized = 0;
    private const byte StateOk = 1;
    private const byte StateErr = 2;

    private readonly T? _ok;
    private readonly TError? _err;
    private readonly byte _state;

    private Result(T ok)
    {
        _ok = ok;
        _err = default;
        _state = StateOk;
    }

    private Result(TError err, bool _)
    {
        _ok = default;
        _err = err;
        _state = StateErr;
    }

    /// <summary>
    /// Gets a value indicating whether this result is in the <c>Ok</c> state.
    /// </summary>
    public bool IsOk => _state == StateOk;

    /// <summary>
    /// Gets a value indicating whether this result is in the <c>Err</c> state.
    /// </summary>
    public bool IsErr => _state == StateErr;

    /// <summary>
    /// Gets a value indicating whether this struct was default-initialized without calling <see cref="Ok"/> or <see cref="Err"/>.
    /// </summary>
    public bool IsUninitialized => _state == StateUninitialized;

    /// <summary>
    /// Creates a successful <see cref="Result{T, TError}"/> containing <paramref name="value"/>.
    /// </summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Idiomatic factory member for Result<T, TError>.")]
    public static Result<T, TError> Ok(T value) => new(value);

    /// <summary>
    /// Creates a failed <see cref="Result{T, TError}"/> containing <paramref name="error"/>.
    /// </summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Idiomatic factory member for Result<T, TError>.")]
    public static Result<T, TError> Err(TError error) => new(error, false);

    /// <summary>
    /// Attempts to extract the <c>Ok</c> value without throwing.
    /// </summary>
    public bool TryGetOk([MaybeNullWhen(false)] out T value)
    {
        if (_state == StateOk)
        {
            value = _ok!;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Attempts to extract the <c>Err</c> value without throwing.
    /// </summary>
    public bool TryGetErr([MaybeNullWhen(false)] out TError error)
    {
        if (_state == StateErr)
        {
            error = _err!;
            return true;
        }

        error = default;
        return false;
    }

    /// <summary>
    /// Returns the contained <c>Ok</c> value, throwing <see cref="InvalidOperationException"/> if <c>Err</c> or uninitialized.
    /// </summary>
    public T Unwrap() => _state switch
    {
        StateOk => _ok!,
        StateErr => throw new InvalidOperationException($"Called Unwrap() on an Err result: {_err}"),
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Returns the contained <c>Ok</c> value, throwing <see cref="InvalidOperationException"/> with <paramref name="message"/> if <c>Err</c> or uninitialized.
    /// </summary>
    public T Expect(string message) => _state switch
    {
        StateOk => _ok!,
        StateErr => throw new InvalidOperationException($"{message}: {_err}"),
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Returns the contained <c>Err</c> value, throwing <see cref="InvalidOperationException"/> if <c>Ok</c> or uninitialized.
    /// </summary>
    public TError UnwrapErr() => _state switch
    {
        StateErr => _err!,
        StateOk => throw new InvalidOperationException($"Called UnwrapErr() on an Ok result: {_ok}"),
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Returns the contained <c>Err</c> value, throwing <see cref="InvalidOperationException"/> with <paramref name="message"/> if <c>Ok</c> or uninitialized.
    /// </summary>
    public TError ExpectErr(string message) => _state switch
    {
        StateErr => _err!,
        StateOk => throw new InvalidOperationException($"{message}: {_ok}"),
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Returns the contained <c>Ok</c> value or <paramref name="defaultValue"/> if <c>Err</c>.
    /// </summary>
    public T UnwrapOr(T defaultValue) => _state switch
    {
        StateOk => _ok!,
        StateErr => defaultValue,
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Returns the contained <c>Ok</c> value or computes a fallback from the error if <c>Err</c>.
    /// </summary>
    public T UnwrapOrElse(Func<TError, T> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return _state switch
        {
            StateOk => _ok!,
            StateErr => fallback(_err!),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Maps a <see cref="Result{T, TError}"/> to <see cref="Result{TResult, TError}"/> by applying <paramref name="selector"/> to an <c>Ok</c> value.
    /// </summary>
    [SuppressMessage("Usage", FerrousDiagnostics.ThrowInNoThrow, Justification = "Throws only on illegal default-initialized Result<T, TError> sentinel state.")]
    public Result<TResult, TError> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return _state switch
        {
            StateOk => Result<TResult, TError>.Ok(selector(_ok!)),
            StateErr => Result<TResult, TError>.Err(_err!),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Maps a <see cref="Result{T, TError}"/> to <see cref="Result{T, TNewError}"/> by applying <paramref name="selector"/> to an <c>Err</c> value.
    /// </summary>
    [SuppressMessage("Usage", FerrousDiagnostics.ThrowInNoThrow, Justification = "Throws only on illegal default-initialized Result<T, TError> sentinel state.")]
    public Result<T, TNewError> MapErr<TNewError>(Func<TError, TNewError> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return _state switch
        {
            StateOk => Result<T, TNewError>.Ok(_ok!),
            StateErr => Result<T, TNewError>.Err(selector(_err!)),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Calls <paramref name="binder"/> if the result is <c>Ok</c>; otherwise propagates the <c>Err</c> value.
    /// </summary>
    [SuppressMessage("Usage", FerrousDiagnostics.ThrowInNoThrow, Justification = "Throws only on illegal default-initialized Result<T, TError> sentinel state.")]
    public Result<TResult, TError> AndThen<TResult>(Func<T, Result<TResult, TError>> binder)
    {
        ArgumentNullException.ThrowIfNull(binder);
        return _state switch
        {
            StateOk => binder(_ok!),
            StateErr => Result<TResult, TError>.Err(_err!),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Calls <paramref name="recovery"/> if the result is <c>Err</c>; otherwise propagates the <c>Ok</c> value.
    /// </summary>
    [SuppressMessage("Usage", FerrousDiagnostics.ThrowInNoThrow, Justification = "Throws only on illegal default-initialized Result<T, TError> sentinel state.")]
    public Result<T, TNewError> OrElse<TNewError>(Func<TError, Result<T, TNewError>> recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        return _state switch
        {
            StateOk => Result<T, TNewError>.Ok(_ok!),
            StateErr => recovery(_err!),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Exhaustively matches both <c>Ok</c> and <c>Err</c> branches, returning a value.
    /// </summary>
    public TResult Match<TResult>(Func<T, TResult> onOk, Func<TError, TResult> onErr)
    {
        ArgumentNullException.ThrowIfNull(onOk);
        ArgumentNullException.ThrowIfNull(onErr);
        return _state switch
        {
            StateOk => onOk(_ok!),
            StateErr => onErr(_err!),
            _ => throw CreateUninitializedException(),
        };
    }

    /// <summary>
    /// Exhaustively matches both <c>Ok</c> and <c>Err</c> branches for side effects.
    /// </summary>
    public void Match(Action<T> onOk, Action<TError> onErr)
    {
        ArgumentNullException.ThrowIfNull(onOk);
        ArgumentNullException.ThrowIfNull(onErr);

        switch (_state)
        {
            case StateOk:
                onOk(_ok!);
                break;
            case StateErr:
                onErr(_err!);
                break;
            default:
                throw CreateUninitializedException();
        }
    }

    /// <summary>
    /// Converts the <c>Ok</c> value into an <see cref="Option{T}"/>, discarding any error.
    /// </summary>
    public Option<T> OkOption() => _state switch
    {
        StateOk => Option<T>.Some(_ok!),
        StateErr => Option<T>.None,
        _ => throw CreateUninitializedException(),
    };

    /// <summary>
    /// Converts the <c>Err</c> value into an <see cref="Option{TError}"/>, discarding any success value.
    /// </summary>
    public Option<TError> ErrOption() => _state switch
    {
        StateOk => Option<TError>.None,
        StateErr => Option<TError>.Some(_err!),
        _ => throw CreateUninitializedException(),
    };

    /// <inheritdoc />
    public bool Equals(Result<T, TError> other)
    {
        if (_state != other._state)
        {
            return false;
        }

        return _state switch
        {
            StateOk => EqualityComparer<T>.Default.Equals(_ok, other._ok),
            StateErr => EqualityComparer<TError>.Default.Equals(_err, other._err),
            _ => true,
        };
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Result<T, TError> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _state switch
    {
        StateOk => HashCode.Combine(StateOk, _ok),
        StateErr => HashCode.Combine(StateErr, _err),
        _ => 0,
    };

    /// <inheritdoc />
    public override string ToString() => _state switch
    {
        StateOk => $"Ok({_ok})",
        StateErr => $"Err({_err})",
        _ => "Uninitialized",
    };

    /// <summary>
    /// Determines whether two <see cref="Result{T, TError}"/> instances are equal.
    /// </summary>
    public static bool operator ==(Result<T, TError> left, Result<T, TError> right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="Result{T, TError}"/> instances are not equal.
    /// </summary>
    public static bool operator !=(Result<T, TError> left, Result<T, TError> right) => !left.Equals(right);

    object? IResultValue.GetOkValue() => _state == StateOk ? _ok : null;

    object? IResultValue.GetErrValue() => _state == StateErr ? _err : null;

    private static InvalidOperationException CreateUninitializedException()
        => new("Cannot operate on a default-initialized Result<T, TError>. Use Result.Ok(...) or Result.Err(...).");
}

/// <summary>
/// Convenience factory methods for creating <see cref="Result{T, TError}"/> instances.
/// </summary>
public static class Result
{
    /// <summary>
    /// Creates a successful <see cref="Result{T, TError}"/>.
    /// </summary>
    public static Result<T, TError> Ok<T, TError>(T value) => Result<T, TError>.Ok(value);

    /// <summary>
    /// Creates a failed <see cref="Result{T, TError}"/>.
    /// </summary>
    public static Result<T, TError> Err<T, TError>(TError error) => Result<T, TError>.Err(error);

    /// <summary>
    /// Executes <paramref name="operation"/> and captures any thrown <see cref="Exception"/> as an <c>Err</c>.
    /// </summary>
    public static Result<T, Exception> Try<T>(Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            return Result<T, Exception>.Ok(operation());
        }
        catch (Exception ex)
        {
            return Result<T, Exception>.Err(ex);
        }
    }
}
