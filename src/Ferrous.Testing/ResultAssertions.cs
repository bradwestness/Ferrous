using Ferrous.Results;

namespace Ferrous.Testing;

/// <summary>
/// Framework-agnostic assertion extensions for <see cref="Result{T, TError}"/> and <see cref="Option{T}"/>.
/// Compatible with xUnit, NUnit, MSTest, and TUnit.
/// </summary>
public static class ResultAssertions
{
    /// <summary>
    /// Asserts that the result is in the <c>Ok</c> state and returns the contained value.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <typeparam name="TError">The error value type.</typeparam>
    /// <param name="result">The result to inspect.</param>
    /// <param name="because">Optional explanation included in the failure message.</param>
    /// <returns>The contained <c>Ok</c> value.</returns>
    public static T AssertOk<T, TError>(this Result<T, TError> result, string? because = null)
    {
        if (result.TryGetOk(out T? value))
        {
            return value!;
        }

        string reason = FormatBecause(because);
        string actual = result.TryGetErr(out TError? error) ? $"Err({error})" : "Uninitialized";
        throw new FerrousAssertionException($"Expected Result to be Ok, but found {actual}.{reason}");
    }

    /// <summary>
    /// Asserts that the result is in the <c>Err</c> state and returns the contained error.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <typeparam name="TError">The error value type.</typeparam>
    /// <param name="result">The result to inspect.</param>
    /// <param name="because">Optional explanation included in the failure message.</param>
    /// <returns>The contained <c>Err</c> value.</returns>
    public static TError AssertErr<T, TError>(this Result<T, TError> result, string? because = null)
    {
        if (result.TryGetErr(out TError? error))
        {
            return error!;
        }

        string reason = FormatBecause(because);
        string actual = result.TryGetOk(out T? value) ? $"Ok({value})" : "Uninitialized";
        throw new FerrousAssertionException($"Expected Result to be Err, but found {actual}.{reason}");
    }

    /// <summary>
    /// Asserts that the option is in the <c>Some</c> state and returns the contained value.
    /// </summary>
    /// <typeparam name="T">The contained value type.</typeparam>
    /// <param name="option">The option to inspect.</param>
    /// <param name="because">Optional explanation included in the failure message.</param>
    /// <returns>The contained <c>Some</c> value.</returns>
    public static T AssertSome<T>(this Option<T> option, string? because = null)
    {
        if (option.TryGetValue(out T? value))
        {
            return value!;
        }

        string reason = FormatBecause(because);
        throw new FerrousAssertionException($"Expected Option to be Some, but found None.{reason}");
    }

    /// <summary>
    /// Asserts that the option is in the <c>None</c> state.
    /// </summary>
    /// <typeparam name="T">The contained value type.</typeparam>
    /// <param name="option">The option to inspect.</param>
    /// <param name="because">Optional explanation included in the failure message.</param>
    public static void AssertNone<T>(this Option<T> option, string? because = null)
    {
        if (option.TryGetValue(out T? value))
        {
            string reason = FormatBecause(because);
            throw new FerrousAssertionException($"Expected Option to be None, but found Some({value}).{reason}");
        }
    }

    private static string FormatBecause(string? because)
    {
        return string.IsNullOrWhiteSpace(because) ? string.Empty : $" Reason: {because}";
    }
}
