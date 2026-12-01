using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// A zero-allocation, stack-only <see cref="ReadOnlySpan{T}"/> guaranteed to contain at least one element
/// (<see cref="Head"/>), eliminating redundant emptiness checks across internal call boundaries.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[NoDefault]
public readonly ref struct NonEmptyReadOnlySpan<T>
{
    private readonly ReadOnlySpan<T> _span;

    internal NonEmptyReadOnlySpan(ReadOnlySpan<T> span)
    {
        _span = span;
    }

    /// <summary>Gets a read-only reference to the guaranteed first element.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public ref readonly T Head => ref EnsureNonEmpty()[0];

    /// <summary>Gets the remaining elements after <see cref="Head"/> (may be empty).</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public ReadOnlySpan<T> Tail => EnsureNonEmpty()[1..];

    /// <summary>Gets the guaranteed non-zero length as <see cref="NonZero{T}"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public NonZero<int> Length => NonZero<int>.CreateUnchecked(EnsureNonEmpty().Length);

    /// <summary>Gets the positive element count as an <see cref="int"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public int Count => EnsureNonEmpty().Length;

    /// <summary>Gets the underlying non-empty <see cref="ReadOnlySpan{T}"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public ReadOnlySpan<T> Span => EnsureNonEmpty();

    /// <summary>Gets a read-only reference to the element at <paramref name="index"/>.</summary>
    /// <param name="index">The zero-based element index.</param>
    public ref readonly T this[int index] => ref EnsureNonEmpty()[index];

    /// <summary>
    /// Attempts to wrap <paramref name="span"/> as a <see cref="NonEmptyReadOnlySpan{T}"/> with zero allocations.
    /// </summary>
    /// <param name="span">The input span.</param>
    /// <param name="result">The non-empty wrapper when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="span"/> is non-empty; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory matching NonZero<T>.TryCreate.")]
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.DefaultValueForbidden, Justification = "TryCreate must assign out parameter on the false return path.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreate(ReadOnlySpan<T> span, out NonEmptyReadOnlySpan<T> result)
    {
        if (span.IsEmpty)
        {
            result = default;
            return false;
        }

        result = new NonEmptyReadOnlySpan<T>(span);
        return true;
    }

    /// <summary>Wraps <paramref name="span"/> as a <see cref="NonEmptyReadOnlySpan{T}"/>, throwing if empty.</summary>
    /// <param name="span">A non-empty span.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="span"/> is empty.</exception>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory matching NonEmptyList<T>.Create.")]
    public static NonEmptyReadOnlySpan<T> Create(ReadOnlySpan<T> span)
    {
        if (span.IsEmpty)
        {
            throw new ArgumentException("Span must contain at least one element.", nameof(span));
        }

        return new NonEmptyReadOnlySpan<T>(span);
    }

    /// <summary>Returns an enumerator for <c>foreach</c> iteration.</summary>
    public ReadOnlySpan<T>.Enumerator GetEnumerator() => EnsureNonEmpty().GetEnumerator();

    /// <summary>Implicitly views a <see cref="NonEmptyReadOnlySpan{T}"/> as a <see cref="ReadOnlySpan{T}"/>.</summary>
    public static implicit operator ReadOnlySpan<T>(NonEmptyReadOnlySpan<T> value) => value.Span;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<T> EnsureNonEmpty()
    {
        if (_span.IsEmpty)
        {
            throw new InvalidOperationException($"Cannot use a default-initialized NonEmptyReadOnlySpan<{typeof(T).Name}>.");
        }

        return _span;
    }
}

/// <summary>
/// A zero-allocation, stack-only mutable <see cref="Span{T}"/> guaranteed to contain at least one element
/// (<see cref="Head"/>).
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[NoDefault]
public readonly ref struct NonEmptySpan<T>
{
    private readonly Span<T> _span;

    private NonEmptySpan(Span<T> span)
    {
        _span = span;
    }

    /// <summary>Gets a writable reference to the guaranteed first element.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public ref T Head => ref EnsureNonEmpty()[0];

    /// <summary>Gets the remaining writable elements after <see cref="Head"/> (may be empty).</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public Span<T> Tail => EnsureNonEmpty()[1..];

    /// <summary>Gets the guaranteed non-zero length as <see cref="NonZero{T}"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public NonZero<int> Length => NonZero<int>.CreateUnchecked(EnsureNonEmpty().Length);

    /// <summary>Gets the positive element count as an <see cref="int"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public int Count => EnsureNonEmpty().Length;

    /// <summary>Gets the underlying non-empty <see cref="Span{T}"/>.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public Span<T> Span => EnsureNonEmpty();

    /// <summary>Gets a writable reference to the element at <paramref name="index"/>.</summary>
    /// <param name="index">The zero-based element index.</param>
    public ref T this[int index] => ref EnsureNonEmpty()[index];

    /// <summary>Returns a read-only <see cref="NonEmptyReadOnlySpan{T}"/> view over this span.</summary>
    public NonEmptyReadOnlySpan<T> AsReadOnly() => new(EnsureNonEmpty());

    /// <summary>
    /// Attempts to wrap <paramref name="span"/> as a <see cref="NonEmptySpan{T}"/> with zero allocations.
    /// </summary>
    /// <param name="span">The input span.</param>
    /// <param name="result">The non-empty wrapper when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="span"/> is non-empty; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory matching NonZero<T>.TryCreate.")]
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.DefaultValueForbidden, Justification = "TryCreate must assign out parameter on the false return path.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryCreate(Span<T> span, out NonEmptySpan<T> result)
    {
        if (span.IsEmpty)
        {
            result = default;
            return false;
        }

        result = new NonEmptySpan<T>(span);
        return true;
    }

    /// <summary>Wraps <paramref name="span"/> as a <see cref="NonEmptySpan{T}"/>, throwing if empty.</summary>
    /// <param name="span">A non-empty span.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="span"/> is empty.</exception>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Smart constructor factory matching NonEmptyList<T>.Create.")]
    public static NonEmptySpan<T> Create(Span<T> span)
    {
        if (span.IsEmpty)
        {
            throw new ArgumentException("Span must contain at least one element.", nameof(span));
        }

        return new NonEmptySpan<T>(span);
    }

    /// <summary>Returns an enumerator for <c>foreach</c> iteration.</summary>
    public Span<T>.Enumerator GetEnumerator() => EnsureNonEmpty().GetEnumerator();

    /// <summary>Implicitly views a <see cref="NonEmptySpan{T}"/> as a <see cref="Span{T}"/>.</summary>
    public static implicit operator Span<T>(NonEmptySpan<T> value) => value.Span;

    /// <summary>Implicitly views a <see cref="NonEmptySpan{T}"/> as a <see cref="ReadOnlySpan{T}"/>.</summary>
    public static implicit operator ReadOnlySpan<T>(NonEmptySpan<T> value) => value.Span;

    /// <summary>Implicitly views a <see cref="NonEmptySpan{T}"/> as a <see cref="NonEmptyReadOnlySpan{T}"/>.</summary>
    public static implicit operator NonEmptyReadOnlySpan<T>(NonEmptySpan<T> value) => value.AsReadOnly();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<T> EnsureNonEmpty()
    {
        if (_span.IsEmpty)
        {
            throw new InvalidOperationException($"Cannot use a default-initialized NonEmptySpan<{typeof(T).Name}>.");
        }

        return _span;
    }
}
