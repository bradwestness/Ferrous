using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// A zero-allocation wrapper guaranteeing a non-zero numeric value (Rust's <c>std::num::NonZero&lt;T&gt;</c>).
/// </summary>
/// <typeparam name="T">A numeric value type implementing <see cref="INumberBase{TSelf}"/>.</typeparam>
[NoDefault]
public readonly struct NonZero<T> : IEquatable<NonZero<T>>, IComparable<NonZero<T>>
    where T : struct, INumberBase<T>, IComparable<T>
{
    private readonly T _value;

    private NonZero(T value)
    {
        _value = value;
    }

    internal static NonZero<T> CreateUnchecked(T value) => new(value);

    /// <summary>Gets the guaranteed non-zero underlying value.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (T.IsZero(_value))
            {
                throw new InvalidOperationException($"Cannot access Value on a default-initialized NonZero<{typeof(T).Name}>.");
            }

            return _value;
        }
    }

    /// <summary>Creates a <see cref="NonZero{T}"/> if <paramref name="value"/> is non-zero; otherwise <see cref="Option{T}.None"/>.</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory matching Rust NonZero::new.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<NonZero<T>> TryCreate(T value)
    {
        return T.IsZero(value) ? Option<NonZero<T>>.None : Option<NonZero<T>>.Some(new NonZero<T>(value));
    }

    /// <inheritdoc />
    public bool Equals(NonZero<T> other) => EqualityComparer<T>.Default.Equals(_value, other._value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NonZero<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _value.GetHashCode();

    /// <inheritdoc />
    public int CompareTo(NonZero<T> other) => _value.CompareTo(other._value);

    /// <inheritdoc />
    public override string ToString() => _value.ToString() ?? string.Empty;

    /// <summary>Equality operator.</summary>
    public static bool operator ==(NonZero<T> left, NonZero<T> right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(NonZero<T> left, NonZero<T> right) => !left.Equals(right);

    /// <summary>Less-than operator.</summary>
    public static bool operator <(NonZero<T> left, NonZero<T> right) => left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal operator.</summary>
    public static bool operator <=(NonZero<T> left, NonZero<T> right) => left.CompareTo(right) <= 0;

    /// <summary>Greater-than operator.</summary>
    public static bool operator >(NonZero<T> left, NonZero<T> right) => left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal operator.</summary>
    public static bool operator >=(NonZero<T> left, NonZero<T> right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// A zero-allocation wrapper guaranteeing a non-null, non-whitespace string.
/// </summary>
[NoDefault]
public readonly struct NonEmptyString : IEquatable<NonEmptyString>, IComparable<NonEmptyString>
{
    private readonly string? _value;

    private NonEmptyString(string value)
    {
        _value = value;
    }

    /// <summary>Gets the guaranteed non-empty underlying string.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public string Value => _value ?? throw new InvalidOperationException("Cannot access Value on a default-initialized NonEmptyString.");

    /// <summary>Gets the length of the underlying string.</summary>
    public int Length => Value.Length;

    /// <summary>Creates a <see cref="NonEmptyString"/> if <paramref name="value"/> is non-null and not whitespace; otherwise <see cref="Option{T}.None"/>.</summary>
    public static Option<NonEmptyString> TryCreate(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? Option<NonEmptyString>.None : Option<NonEmptyString>.Some(new NonEmptyString(value));
    }

    /// <inheritdoc />
    public bool Equals(NonEmptyString other) => string.Equals(_value, other._value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NonEmptyString other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _value is null ? 0 : StringComparer.Ordinal.GetHashCode(_value);

    /// <inheritdoc />
    public int CompareTo(NonEmptyString other) => string.CompareOrdinal(_value, other._value);

    /// <inheritdoc />
    public override string ToString() => Value;

    /// <summary>Equality operator.</summary>
    public static bool operator ==(NonEmptyString left, NonEmptyString right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(NonEmptyString left, NonEmptyString right) => !left.Equals(right);

    /// <summary>Less-than operator.</summary>
    public static bool operator <(NonEmptyString left, NonEmptyString right) => left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal operator.</summary>
    public static bool operator <=(NonEmptyString left, NonEmptyString right) => left.CompareTo(right) <= 0;

    /// <summary>Greater-than operator.</summary>
    public static bool operator >(NonEmptyString left, NonEmptyString right) => left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal operator.</summary>
    public static bool operator >=(NonEmptyString left, NonEmptyString right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// An immutable, read-only list guaranteed to contain at least one element (<see cref="Head"/>).
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public sealed class NonEmptyList<T> : IReadOnlyList<T>
{
    private readonly T[] _items;

    private NonEmptyList(T[] items)
    {
        _items = items;
    }

    /// <summary>Gets the guaranteed first element without throwing.</summary>
    public T Head => _items[0];

    /// <inheritdoc />
    public int Count => _items.Length;

    /// <inheritdoc />
    public T this[int index] => _items[index];

    /// <summary>Creates a <see cref="NonEmptyList{T}"/> from a guaranteed head element and optional tail elements.</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory.")]
    public static NonEmptyList<T> Create(T head, params T[] tail)
    {
        ArgumentNullException.ThrowIfNull(tail);
        var items = new T[tail.Length + 1];
        items[0] = head;
        Array.Copy(tail, 0, items, 1, tail.Length);
        return new NonEmptyList<T>(items);
    }

    /// <summary>Creates a <see cref="NonEmptyList{T}"/> if <paramref name="source"/> contains at least one element; otherwise <see cref="Option{T}.None"/>.</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory.")]
    public static Option<NonEmptyList<T>> TryCreate(IEnumerable<T>? source)
    {
        if (source is null)
        {
            return Option<NonEmptyList<T>>.None;
        }

        T[] items = source as T[] is { } arr ? (T[])arr.Clone() : [.. source];
        return items.Length == 0
            ? Option<NonEmptyList<T>>.None
            : Option<NonEmptyList<T>>.Some(new NonEmptyList<T>(items));
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
}
