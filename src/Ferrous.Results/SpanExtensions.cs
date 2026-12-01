using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// Zero-allocation Rust-inspired slicing and iteration extensions for <see cref="ReadOnlySpan{T}"/> and <see cref="Span{T}"/>:
/// <c>TrySplitOnce</c>, <c>TryRSplitOnce</c>, <c>Windows</c>, and <c>Chunks</c>.
/// </summary>
public static class SpanExtensions
{
    /// <summary>
    /// Splits <paramref name="source"/> on the first occurrence of <paramref name="separator"/> into
    /// <paramref name="left"/> and <paramref name="right"/> (Rust's <c>str::split_once</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The span to split.</param>
    /// <param name="separator">The delimiter element.</param>
    /// <param name="left">The slice before the first separator, or empty when not found.</param>
    /// <param name="right">The slice after the first separator, or empty when not found.</param>
    /// <returns><see langword="true"/> if <paramref name="separator"/> was found; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TrySplitOnce<T>(
        this ReadOnlySpan<T> source,
        T separator,
        out ReadOnlySpan<T> left,
        out ReadOnlySpan<T> right)
        where T : IEquatable<T>?
    {
        int index = source.IndexOf(separator);
        if (index < 0)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        left = source[..index];
        right = source[(index + 1)..];
        return true;
    }

    /// <summary>
    /// Splits <paramref name="source"/> on the first occurrence of <paramref name="separator"/> into
    /// <paramref name="left"/> and <paramref name="right"/> (Rust's <c>str::split_once</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The span to split.</param>
    /// <param name="separator">The non-empty delimiter sequence.</param>
    /// <param name="left">The slice before the first separator, or empty when not found.</param>
    /// <param name="right">The slice after the first separator, or empty when not found.</param>
    /// <returns><see langword="true"/> if <paramref name="separator"/> is non-empty and was found; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TrySplitOnce<T>(
        this ReadOnlySpan<T> source,
        ReadOnlySpan<T> separator,
        out ReadOnlySpan<T> left,
        out ReadOnlySpan<T> right)
        where T : IEquatable<T>?
    {
        if (separator.IsEmpty)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        int index = source.IndexOf(separator);
        if (index < 0)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        left = source[..index];
        right = source[(index + separator.Length)..];
        return true;
    }

    /// <summary>
    /// Splits <paramref name="source"/> on the last occurrence of <paramref name="separator"/> into
    /// <paramref name="left"/> and <paramref name="right"/> (Rust's <c>str::rsplit_once</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The span to split.</param>
    /// <param name="separator">The delimiter element.</param>
    /// <param name="left">The slice before the last separator, or empty when not found.</param>
    /// <param name="right">The slice after the last separator, or empty when not found.</param>
    /// <returns><see langword="true"/> if <paramref name="separator"/> was found; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRSplitOnce<T>(
        this ReadOnlySpan<T> source,
        T separator,
        out ReadOnlySpan<T> left,
        out ReadOnlySpan<T> right)
        where T : IEquatable<T>?
    {
        int index = source.LastIndexOf(separator);
        if (index < 0)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        left = source[..index];
        right = source[(index + 1)..];
        return true;
    }

    /// <summary>
    /// Splits <paramref name="source"/> on the last occurrence of <paramref name="separator"/> into
    /// <paramref name="left"/> and <paramref name="right"/> (Rust's <c>str::rsplit_once</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The span to split.</param>
    /// <param name="separator">The non-empty delimiter sequence.</param>
    /// <param name="left">The slice before the last separator, or empty when not found.</param>
    /// <param name="right">The slice after the last separator, or empty when not found.</param>
    /// <returns><see langword="true"/> if <paramref name="separator"/> is non-empty and was found; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryRSplitOnce<T>(
        this ReadOnlySpan<T> source,
        ReadOnlySpan<T> separator,
        out ReadOnlySpan<T> left,
        out ReadOnlySpan<T> right)
        where T : IEquatable<T>?
    {
        if (separator.IsEmpty)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        int index = source.LastIndexOf(separator);
        if (index < 0)
        {
            left = ReadOnlySpan<T>.Empty;
            right = ReadOnlySpan<T>.Empty;
            return false;
        }

        left = source[..index];
        right = source[(index + separator.Length)..];
        return true;
    }

    /// <summary>
    /// Returns a zero-allocation <c>foreach</c> enumerable yielding all contiguous overlapping windows
    /// of exact length <paramref name="size"/> (Rust's <c>slice::windows</c>).
    /// Yields nothing if <paramref name="source"/> is shorter than <paramref name="size"/>.
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The source span.</param>
    /// <param name="size">The positive window length.</param>
    /// <returns>A stack-allocated <see cref="ReadOnlySpanWindows{T}"/> enumerable.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="size"/> is less than or equal to zero.</exception>
    public static ReadOnlySpanWindows<T> Windows<T>(this ReadOnlySpan<T> source, int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new ReadOnlySpanWindows<T>(source, size);
    }

    /// <summary>
    /// Returns a zero-allocation <c>foreach</c> enumerable yielding all contiguous overlapping read-only windows
    /// of exact length <paramref name="size"/> (Rust's <c>slice::windows</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The source span.</param>
    /// <param name="size">The positive window length.</param>
    /// <returns>A stack-allocated <see cref="ReadOnlySpanWindows{T}"/> enumerable.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="size"/> is less than or equal to zero.</exception>
    public static ReadOnlySpanWindows<T> Windows<T>(this Span<T> source, int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new ReadOnlySpanWindows<T>(source, size);
    }

    /// <summary>
    /// Returns a zero-allocation <c>foreach</c> enumerable yielding non-overlapping chunks of up to
    /// <paramref name="size"/> elements (Rust's <c>slice::chunks</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The source span.</param>
    /// <param name="size">The positive maximum chunk length.</param>
    /// <returns>A stack-allocated <see cref="ReadOnlySpanChunks{T}"/> enumerable.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="size"/> is less than or equal to zero.</exception>
    public static ReadOnlySpanChunks<T> Chunks<T>(this ReadOnlySpan<T> source, int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new ReadOnlySpanChunks<T>(source, size);
    }

    /// <summary>
    /// Returns a zero-allocation <c>foreach</c> enumerable yielding non-overlapping writable chunks of up to
    /// <paramref name="size"/> elements (Rust's <c>slice::chunks_mut</c>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The source span.</param>
    /// <param name="size">The positive maximum chunk length.</param>
    /// <returns>A stack-allocated <see cref="SpanChunks{T}"/> enumerable.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="size"/> is less than or equal to zero.</exception>
    public static SpanChunks<T> Chunks<T>(this Span<T> source, int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new SpanChunks<T>(source, size);
    }
}

/// <summary>
/// A zero-allocation <c>ref struct</c> enumerable over contiguous overlapping windows of a <see cref="ReadOnlySpan{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public ref struct ReadOnlySpanWindows<T>
{
    private readonly ReadOnlySpan<T> _source;
    private readonly int _size;
    private int _index;

    internal ReadOnlySpanWindows(ReadOnlySpan<T> source, int size)
    {
        _source = source;
        _size = size;
        _index = -1;
    }

    /// <summary>Gets the current window slice.</summary>
    public readonly ReadOnlySpan<T> Current => _source.Slice(_index, _size);

    /// <summary>Returns this enumerator for <c>foreach</c> iteration.</summary>
    public readonly ReadOnlySpanWindows<T> GetEnumerator() => new(_source, _size);

    /// <summary>Advances to the next window.</summary>
    /// <returns><see langword="true"/> if another window is available; otherwise <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        int next = _index + 1;
        if (next + _size > _source.Length)
        {
            return false;
        }

        _index = next;
        return true;
    }
}

/// <summary>
/// A zero-allocation <c>ref struct</c> enumerable over non-overlapping chunks of a <see cref="ReadOnlySpan{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public ref struct ReadOnlySpanChunks<T>
{
    private readonly ReadOnlySpan<T> _source;
    private readonly int _size;
    private int _offset;
    private int _currentLength;

    internal ReadOnlySpanChunks(ReadOnlySpan<T> source, int size)
    {
        _source = source;
        _size = size;
        _offset = -1;
        _currentLength = 0;
    }

    /// <summary>Gets the current chunk slice.</summary>
    public readonly ReadOnlySpan<T> Current => _source.Slice(_offset, _currentLength);

    /// <summary>Returns this enumerator for <c>foreach</c> iteration.</summary>
    public readonly ReadOnlySpanChunks<T> GetEnumerator() => new(_source, _size);

    /// <summary>Advances to the next chunk.</summary>
    /// <returns><see langword="true"/> if another chunk is available; otherwise <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        int nextOffset = _offset < 0 ? 0 : _offset + _currentLength;
        if (nextOffset >= _source.Length)
        {
            return false;
        }

        _offset = nextOffset;
        _currentLength = Math.Min(_size, _source.Length - nextOffset);
        return true;
    }
}

/// <summary>
/// A zero-allocation <c>ref struct</c> enumerable over non-overlapping writable chunks of a <see cref="Span{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public ref struct SpanChunks<T>
{
    private readonly Span<T> _source;
    private readonly int _size;
    private int _offset;
    private int _currentLength;

    internal SpanChunks(Span<T> source, int size)
    {
        _source = source;
        _size = size;
        _offset = -1;
        _currentLength = 0;
    }

    /// <summary>Gets the current writable chunk slice.</summary>
    public readonly Span<T> Current => _source.Slice(_offset, _currentLength);

    /// <summary>Returns this enumerator for <c>foreach</c> iteration.</summary>
    public readonly SpanChunks<T> GetEnumerator() => new(_source, _size);

    /// <summary>Advances to the next chunk.</summary>
    /// <returns><see langword="true"/> if another chunk is available; otherwise <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        int nextOffset = _offset < 0 ? 0 : _offset + _currentLength;
        if (nextOffset >= _source.Length)
        {
            return false;
        }

        _offset = nextOffset;
        _currentLength = Math.Min(_size, _source.Length - nextOffset);
        return true;
    }
}
