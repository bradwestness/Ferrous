namespace Ferrous.Results;

/// <summary>
/// Non-generic inspection contract implemented by <see cref="Result{T, TError}"/> so framework integrations
/// (such as ASP.NET Core endpoint filters) can inspect boxed results without reflection or trimming warnings.
/// </summary>
public interface IResultValue
{
    /// <summary>Gets a value indicating whether the result is in the <c>Ok</c> state.</summary>
    bool IsOk { get; }

    /// <summary>Gets a value indicating whether the result is in the <c>Err</c> state.</summary>
    bool IsErr { get; }

    /// <summary>Gets the boxed <c>Ok</c> value if <see cref="IsOk"/> is <see langword="true"/>; otherwise <see langword="null"/>.</summary>
    object? GetOkValue();

    /// <summary>Gets the boxed <c>Err</c> value if <see cref="IsErr"/> is <see langword="true"/>; otherwise <see langword="null"/>.</summary>
    object? GetErrValue();
}

/// <summary>
/// Non-generic inspection contract implemented by <see cref="Option{T}"/> so framework integrations
/// (such as ASP.NET Core endpoint filters) can inspect boxed options without reflection or trimming warnings.
/// </summary>
public interface IOptionValue
{
    /// <summary>Gets a value indicating whether the option contains a value.</summary>
    bool IsSome { get; }

    /// <summary>Gets the boxed contained value if <see cref="IsSome"/> is <see langword="true"/>; otherwise <see langword="null"/>.</summary>
    object? GetSomeValue();
}
