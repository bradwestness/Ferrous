using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// A zero-allocation, fixed-capacity list over a caller-provided <see cref="Span{T}"/>
/// (such as <c>stackalloc</c> or an <c>[InlineArray]</c> slice), inspired by Rust's <c>arrayvec::ArrayVec</c>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public ref struct FixedList<T>
{
    private readonly Span<T> _buffer;
    private int _count;

    /// <summary>Initializes a new empty <see cref="FixedList{T}"/> backed by <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The fixed-capacity backing storage.</param>
    public FixedList(Span<T> buffer)
    {
        _buffer = buffer;
        _count = 0;
    }

    /// <summary>Gets the number of elements currently stored.</summary>
    public readonly int Count => _count;

    /// <summary>Gets the maximum number of elements this list can hold.</summary>
    public readonly int Capacity => _buffer.Length;

    /// <summary>Gets the number of additional elements that can be pushed before the list is full.</summary>
    public readonly int RemainingCapacity => _buffer.Length - _count;

    /// <summary>Gets a value indicating whether the list contains zero elements.</summary>
    public readonly bool IsEmpty => _count == 0;

    /// <summary>Gets a value indicating whether the list has reached <see cref="Capacity"/>.</summary>
    public readonly bool IsFull => _count == _buffer.Length;

    /// <summary>Gets a writable <see cref="Span{T}"/> over the elements pushed so far.</summary>
    public readonly Span<T> WrittenSpan => _buffer[.._count];

    /// <summary>Gets a <see cref="ReadOnlySpan{T}"/> over the elements pushed so far.</summary>
    public readonly ReadOnlySpan<T> WrittenReadOnlySpan => _buffer[.._count];

    /// <summary>Gets a reference to the element at <paramref name="index"/> within the written slice.</summary>
    /// <param name="index">The zero-based element index.</param>
    public readonly ref T this[int index] => ref _buffer[.._count][index];

    /// <summary>Attempts to append <paramref name="item"/> without allocating.</summary>
    /// <param name="item">The element to push.</param>
    /// <returns><see langword="true"/> if appended; <see langword="false"/> if the list is full.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPush(T item)
    {
        if (_count >= _buffer.Length)
        {
            return false;
        }

        _buffer[_count] = item;
        _count++;
        return true;
    }

    /// <summary>
    /// Attempts to append all elements from <paramref name="items"/> atomically.
    /// If insufficient capacity remains, no elements are written and <see langword="false"/> is returned.
    /// </summary>
    /// <param name="items">The elements to append.</param>
    /// <returns><see langword="true"/> if all elements fit and were copied; otherwise <see langword="false"/>.</returns>
    public bool TryPushRange(scoped ReadOnlySpan<T> items)
    {
        if (items.Length > _buffer.Length - _count)
        {
            return false;
        }

        items.CopyTo(_buffer[_count..]);
        _count += items.Length;
        return true;
    }

    /// <summary>Removes and returns the last element, or <see langword="false"/> if the list is empty.</summary>
    /// <param name="item">The popped element when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if an element was popped; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "Clearing vacated reference slot requires default! to prevent GC retention.")]
    public bool TryPop([MaybeNullWhen(false)] out T item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        _count--;
        item = _buffer[_count];
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _buffer[_count] = default!;
        }

        return true;
    }

    /// <summary>Resets <see cref="Count"/> to zero, clearing reference-containing slots to avoid retention.</summary>
    public void Clear()
    {
        if (_count > 0 && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _buffer[.._count].Clear();
        }

        _count = 0;
    }
}
