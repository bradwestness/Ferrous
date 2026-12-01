using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// A zero-allocation Clone-on-Write string view (Rust's <c>std::borrow::Cow&lt;'a, str&gt;</c>)
/// holding either a borrowed <see cref="ReadOnlySpan{T}"/> of <see cref="char"/> or an owned <see cref="string"/>.
/// Enables allocation-free fast paths for escaping, normalization, and formatting when input needs no modification.
/// </summary>
public readonly ref struct CowStr
{
    private readonly ReadOnlySpan<char> _borrowed;
    private readonly string? _owned;

    private CowStr(ReadOnlySpan<char> borrowed)
    {
        _borrowed = borrowed;
        _owned = null;
    }

    private CowStr(string owned)
    {
        _borrowed = ReadOnlySpan<char>.Empty;
        _owned = owned;
    }

    /// <summary>Gets a value indicating whether this instance wraps an owned <see cref="string"/>.</summary>
    public bool IsOwned => _owned is not null;

    /// <summary>Gets a value indicating whether this instance borrows a <see cref="ReadOnlySpan{T}"/>.</summary>
    public bool IsBorrowed => _owned is null;

    /// <summary>Gets the character length of the borrowed or owned text.</summary>
    public int Length => _owned is not null ? _owned.Length : _borrowed.Length;

    /// <summary>Gets a value indicating whether the text is empty.</summary>
    public bool IsEmpty => Length == 0;

    /// <summary>Creates a borrowed <see cref="CowStr"/> over <paramref name="value"/> with zero allocations.</summary>
    /// <param name="value">The borrowed character span.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CowStr Borrowed(ReadOnlySpan<char> value) => new(value);

    /// <summary>Creates an owned <see cref="CowStr"/> wrapping <paramref name="value"/>.</summary>
    /// <param name="value">The owned string.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CowStr Owned(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new CowStr(value);
    }

    /// <summary>Returns a <see cref="ReadOnlySpan{T}"/> view without allocating.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<char> AsSpan() => _owned is not null ? _owned.AsSpan() : _borrowed;

    /// <summary>
    /// Returns the underlying <see cref="string"/> if already owned; otherwise allocates a new <see cref="string"/>
    /// from the borrowed span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string ToOwned() => _owned ?? _borrowed.ToString();

    /// <summary>Compares the character contents of this <see cref="CowStr"/> with <paramref name="other"/>.</summary>
    public bool Equals(CowStr other) => AsSpan().SequenceEqual(other.AsSpan());

    /// <summary>Compares the character contents of this <see cref="CowStr"/> with <paramref name="other"/>.</summary>
    public bool Equals(ReadOnlySpan<char> other) => AsSpan().SequenceEqual(other);

    /// <inheritdoc />
    public override string ToString() => ToOwned();

    /// <summary>Implicitly wraps a borrowed <see cref="ReadOnlySpan{T}"/> as a <see cref="CowStr"/>.</summary>
    public static implicit operator CowStr(ReadOnlySpan<char> value) => Borrowed(value);

    /// <summary>Implicitly wraps an owned <see cref="string"/> as a <see cref="CowStr"/>.</summary>
    public static implicit operator CowStr(string value) => Owned(value);
}

/// <summary>
/// Factory methods for creating heap-storable Clone-on-Write slices (<see cref="CowMemory{T}"/>).
/// </summary>
public static class CowMemory
{
    /// <summary>Creates a borrowed <see cref="CowMemory{T}"/> over <paramref name="value"/> with zero allocations.</summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="value">The borrowed memory slice.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CowMemory<T> Borrowed<T>(ReadOnlyMemory<T> value) => new(value);

    /// <summary>Creates an owned <see cref="CowMemory{T}"/> wrapping <paramref name="value"/>.</summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="value">The owned array.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CowMemory<T> Owned<T>(T[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new CowMemory<T>(value);
    }
}

/// <summary>
/// A heap-storable Clone-on-Write slice (Rust's <c>std::borrow::Cow&lt;'a, [T]&gt;</c>) holding either a
/// borrowed <see cref="ReadOnlyMemory{T}"/> or an owned <typeparamref name="T"/> array.
/// Safe for use across <c>async</c> boundaries and inside fields.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public readonly struct CowMemory<T> : IEquatable<CowMemory<T>>
{
    private readonly ReadOnlyMemory<T> _borrowed;
    private readonly T[]? _owned;

    internal CowMemory(ReadOnlyMemory<T> borrowed)
    {
        _borrowed = borrowed;
        _owned = null;
    }

    internal CowMemory(T[] owned)
    {
        _borrowed = ReadOnlyMemory<T>.Empty;
        _owned = owned;
    }

    /// <summary>Gets a value indicating whether this instance holds an owned array.</summary>
    public bool IsOwned => _owned is not null;

    /// <summary>Gets a value indicating whether this instance borrows a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public bool IsBorrowed => _owned is null;

    /// <summary>Gets the number of elements in the borrowed or owned slice.</summary>
    public int Length => _owned is not null ? _owned.Length : _borrowed.Length;

    /// <summary>Gets a value indicating whether the slice is empty.</summary>
    public bool IsEmpty => Length == 0;

    /// <summary>Gets a <see cref="ReadOnlyMemory{T}"/> view without allocating.</summary>
    public ReadOnlyMemory<T> Memory => _owned is not null ? _owned.AsMemory() : _borrowed;

    /// <summary>Gets a <see cref="ReadOnlySpan{T}"/> view without allocating.</summary>
    public ReadOnlySpan<T> Span => _owned is not null ? _owned.AsSpan() : _borrowed.Span;

    /// <summary>
    /// Returns the underlying owned array if already owned; otherwise copies the borrowed slice into a new array.
    /// </summary>
    public T[] ToOwned() => _owned ?? _borrowed.ToArray();

    /// <inheritdoc />
    public bool Equals(CowMemory<T> other) => Span.SequenceEqual(other.Span, EqualityComparer<T>.Default);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is CowMemory<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (T item in Span)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }

    /// <summary>Equality operator.</summary>
    public static bool operator ==(CowMemory<T> left, CowMemory<T> right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(CowMemory<T> left, CowMemory<T> right) => !left.Equals(right);
}
