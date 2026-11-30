using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// Rust-inspired bounds-safe <c>.Get(...)</c> indexing extensions returning <see cref="Option{T}"/>
/// instead of throwing <see cref="IndexOutOfRangeException"/> or <see cref="KeyNotFoundException"/>.
/// </summary>
public static class SafeCollectionExtensions
{
    /// <summary>Returns the element at <paramref name="index"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> Get<T>(this T[] array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        return index >= 0 && index < array.Length ? Option<T>.Some(array[index]) : Option<T>.None;
    }

    /// <summary>Returns the element at <paramref name="index"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> Get<T>(this ReadOnlySpan<T> span, int index)
    {
        return index >= 0 && index < span.Length ? Option<T>.Some(span[index]) : Option<T>.None;
    }

    /// <summary>Returns the element at <paramref name="index"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> Get<T>(this Span<T> span, int index)
    {
        return index >= 0 && index < span.Length ? Option<T>.Some(span[index]) : Option<T>.None;
    }

    /// <summary>Returns the element at <paramref name="index"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> Get<T>(this List<T> list, int index)
    {
        ArgumentNullException.ThrowIfNull(list);
        return index >= 0 && index < list.Count ? Option<T>.Some(list[index]) : Option<T>.None;
    }

    /// <summary>Returns the element at <paramref name="index"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> Get<T>(this IReadOnlyList<T> list, int index)
    {
        ArgumentNullException.ThrowIfNull(list);
        return index >= 0 && index < list.Count ? Option<T>.Some(list[index]) : Option<T>.None;
    }

    /// <summary>Returns the value for <paramref name="key"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if not found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<TValue> Get<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        return dictionary.TryGetValue(key, out TValue? value) ? Option<TValue>.Some(value) : Option<TValue>.None;
    }

    /// <summary>Returns the value for <paramref name="key"/> as <see cref="Option{T}.Some"/>, or <see cref="Option{T}.None"/> if not found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<TValue> Get<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(dictionary);
        return dictionary.TryGetValue(key, out TValue? value) ? Option<TValue>.Some(value) : Option<TValue>.None;
    }
}
