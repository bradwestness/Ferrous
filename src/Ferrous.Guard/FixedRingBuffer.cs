using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// A zero-allocation, fixed-capacity FIFO ring buffer over a caller-provided <see cref="Span{T}"/>
/// (useful for sliding telemetry windows, retry histories, and parser token lookahead).
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public ref struct FixedRingBuffer<T>
{
    private readonly Span<T> _buffer;
    private int _head;
    private int _count;

    /// <summary>Initializes a new empty <see cref="FixedRingBuffer{T}"/> backed by <paramref name="buffer"/>.</summary>
    /// <param name="buffer">The fixed-capacity backing storage.</param>
    public FixedRingBuffer(Span<T> buffer)
    {
        _buffer = buffer;
        _head = 0;
        _count = 0;
    }

    /// <summary>Gets the number of elements currently buffered.</summary>
    public readonly int Count => _count;

    /// <summary>Gets the maximum capacity of the ring buffer.</summary>
    public readonly int Capacity => _buffer.Length;

    /// <summary>Gets a value indicating whether the ring buffer is empty.</summary>
    public readonly bool IsEmpty => _count == 0;

    /// <summary>Gets a value indicating whether the ring buffer is full.</summary>
    public readonly bool IsFull => _count == _buffer.Length;

    /// <summary>Gets a reference to the logical FIFO element at <paramref name="index"/> (<c>0</c> is oldest).</summary>
    /// <param name="index">The zero-based logical index.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="index"/> is out of range.</exception>
    public readonly ref T this[int index]
    {
        get
        {
            if (index < 0 || index >= _count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return ref _buffer[PhysicalIndex(index)];
        }
    }

    /// <summary>Attempts to enqueue <paramref name="item"/> at the tail without overwriting existing elements.</summary>
    /// <param name="item">The element to enqueue.</param>
    /// <returns><see langword="true"/> if enqueued; <see langword="false"/> if the ring buffer is full.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnqueue(T item)
    {
        if (_count >= _buffer.Length)
        {
            return false;
        }

        _buffer[PhysicalIndex(_count)] = item;
        _count++;
        return true;
    }

    /// <summary>
    /// Enqueues <paramref name="item"/> at the tail, overwriting and discarding the oldest element if full.
    /// </summary>
    /// <param name="item">The element to enqueue.</param>
    /// <exception cref="InvalidOperationException">Thrown when <see cref="Capacity"/> is zero.</exception>
    public void EnqueueOverwrite(T item)
    {
        if (_buffer.IsEmpty)
        {
            throw new InvalidOperationException("Cannot enqueue into a zero-capacity FixedRingBuffer.");
        }

        if (_count < _buffer.Length)
        {
            _buffer[PhysicalIndex(_count)] = item;
            _count++;
            return;
        }

        _buffer[_head] = item;
        _head = Advance(_head);
    }

    /// <summary>Removes and returns the oldest element, or <see langword="false"/> if empty.</summary>
    /// <param name="item">The dequeued element when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if an element was dequeued; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "Clearing vacated reference slot requires default! to prevent GC retention.")]
    public bool TryDequeue([MaybeNullWhen(false)] out T item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        item = _buffer[_head];
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _buffer[_head] = default!;
        }

        _head = Advance(_head);
        _count--;
        return true;
    }

    /// <summary>Reads the oldest element without removing it, or returns <see langword="false"/> if empty.</summary>
    /// <param name="item">The oldest element when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if the ring buffer is non-empty; otherwise <see langword="false"/>.</returns>
    public readonly bool TryPeek([MaybeNullWhen(false)] out T item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        item = _buffer[_head];
        return true;
    }

    /// <summary>Copies all buffered elements in FIFO order into <paramref name="destination"/>.</summary>
    /// <param name="destination">A span with length at least <see cref="Count"/>.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="destination"/> is shorter than <see cref="Count"/>.</exception>
    public readonly void CopyTo(scoped Span<T> destination)
    {
        if (destination.Length < _count)
        {
            throw new ArgumentException("Destination span is shorter than the number of buffered elements.", nameof(destination));
        }

        if (_count == 0)
        {
            return;
        }

        if (_buffer.Overlaps(destination))
        {
            throw new ArgumentException("Destination span must not overlap the ring buffer's backing storage.", nameof(destination));
        }

        int firstSegmentLength = Math.Min(_count, _buffer.Length - _head);
        _buffer.Slice(_head, firstSegmentLength).CopyTo(destination);

        int remaining = _count - firstSegmentLength;
        if (remaining > 0)
        {
            _buffer[..remaining].CopyTo(destination[firstSegmentLength..]);
        }
    }

    /// <summary>Removes all elements from the ring buffer, clearing reference-containing slots.</summary>
    public void Clear()
    {
        if (_count > 0 && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            int firstSegmentLength = Math.Min(_count, _buffer.Length - _head);
            _buffer.Slice(_head, firstSegmentLength).Clear();
            int remaining = _count - firstSegmentLength;
            if (remaining > 0)
            {
                _buffer[..remaining].Clear();
            }
        }

        _head = 0;
        _count = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int PhysicalIndex(int logicalIndex)
    {
        uint sum = checked((uint)_head) + checked((uint)logicalIndex);
        uint length = checked((uint)_buffer.Length);
        return checked((int)(sum >= length ? sum - length : sum));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int Advance(int index)
    {
        int next = index + 1;
        return next == _buffer.Length ? 0 : next;
    }
}
