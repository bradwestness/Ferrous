using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ferrous.Concurrency;

/// <summary>
/// Factory methods for creating wait-free, zero-allocation single-producer / single-consumer ring buffers
/// split into dedicated <see cref="SpscProducer{T}"/> and <see cref="SpscConsumer{T}"/> endpoints.
/// </summary>
public static class SpscRingBuffer
{
    /// <summary>
    /// Creates a bounded power-of-two <see cref="SpscRingBuffer{T}"/> and splits it into a single
    /// <see cref="SpscProducer{T}"/> and a single <see cref="SpscConsumer{T}"/>.
    /// </summary>
    /// <typeparam name="T">The element type transported through the ring buffer.</typeparam>
    /// <param name="capacity">Ring capacity (must be a positive power of two).</param>
    /// <returns>A paired producer and consumer sharing the wait-free ring buffer.</returns>
    public static (SpscProducer<T> Producer, SpscConsumer<T> Consumer) Create<T>(int capacity)
    {
        var ring = new SpscRingBuffer<T>(capacity);
        return ring.Split();
    }
}

/// <summary>
/// A bounded, power-of-two, wait-free single-producer / single-consumer (SPSC) ring buffer with
/// cache-line-padded head and tail cursors, cached peer indices, and zero steady-state heap allocations.
/// </summary>
/// <remarks>
/// <para>
/// Inspired by Rust's <c>rtrb</c> / <c>ringbuf</c>: exactly one producer thread may call
/// <see cref="TryWrite(in T)"/> / <see cref="TryWrite(ReadOnlySpan{T})"/> and at most one consumer
/// thread may concurrently call <see cref="TryRead(out T)"/> / <see cref="TryRead(Span{T})"/> /
/// <see cref="TryPeek(out T)"/>. Producer and consumer indices are spaced onto separate 128-byte lines
/// to prevent false sharing across cores (x86_64 and ARM64).
/// </para>
/// <para>
/// For multi-producer / multi-consumer async channels, use <see cref="TypedChannel"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type stored in the ring buffer.</typeparam>
public sealed class SpscRingBuffer<T>
{
    private readonly T[] _buffer;
    private readonly long _mask;
    private readonly int _capacity;
    private int _split;

    // Separate 128-byte padded structs so producer writes never false-share with consumer writes.
    private SpscPaddedCursor _producer;
    private SpscPaddedCursor _consumer;

    /// <summary>
    /// Initializes a new <see cref="SpscRingBuffer{T}"/> with power-of-two <paramref name="capacity"/>.
    /// </summary>
    /// <param name="capacity">Exact element capacity of the ring buffer (must be a positive power of two).</param>
    public SpscRingBuffer(int capacity)
    {
        if (capacity <= 0 || !BitOperations.IsPow2(capacity))
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "SPSC ring buffer capacity must be a positive power of two.");
        }

        _capacity = capacity;
        _mask = capacity - 1;
        _buffer = new T[capacity];
    }

    /// <summary>Gets the exact fixed element capacity of this ring buffer.</summary>
    public int Capacity => _capacity;

    /// <summary>Gets the approximate number of elements currently buffered.</summary>
    public int Count
    {
        get
        {
            long tail = Volatile.Read(ref _producer.Index);
            long head = Volatile.Read(ref _consumer.Index);
            long diff = tail - head;
            return diff <= 0 ? 0 : diff >= _capacity ? _capacity : checked((int)diff);
        }
    }

    /// <summary>Gets a value indicating whether the buffer currently appears empty.</summary>
    public bool IsEmpty => Volatile.Read(ref _producer.Index) == Volatile.Read(ref _consumer.Index);

    /// <summary>Gets a value indicating whether the buffer currently appears full.</summary>
    public bool IsFull => Volatile.Read(ref _producer.Index) - Volatile.Read(ref _consumer.Index) >= _capacity;

    /// <summary>
    /// Splits this ring buffer into a single <see cref="SpscProducer{T}"/> and <see cref="SpscConsumer{T}"/> pair.
    /// May only be called once per ring buffer instance.
    /// </summary>
    /// <returns>The paired producer and consumer handles.</returns>
    /// <exception cref="InvalidOperationException">Thrown if <see cref="Split"/> was already called.</exception>
    public (SpscProducer<T> Producer, SpscConsumer<T> Consumer) Split()
    {
        if (Interlocked.Exchange(ref _split, 1) != 0)
        {
            throw new InvalidOperationException("SpscRingBuffer has already been split into producer/consumer endpoints.");
        }

        return (new SpscProducer<T>(this), new SpscConsumer<T>(this));
    }

    /// <summary>
    /// Attempts to write a single element into the ring buffer without blocking or allocating.
    /// Must only be called by the single producer.
    /// </summary>
    /// <param name="item">The element to enqueue.</param>
    /// <returns><see langword="true"/> if enqueued; <see langword="false"/> if the buffer is full.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(in T item)
    {
        long tail = _producer.Index;
        if (tail - _producer.CachedPeer >= _capacity)
        {
            long head = Volatile.Read(ref _consumer.Index);
            _producer.CachedPeer = head;
            if (tail - head >= _capacity)
            {
                return false;
            }
        }

        _buffer[checked((int)(tail & _mask))] = item;
        Volatile.Write(ref _producer.Index, tail + 1);
        return true;
    }

    /// <summary>
    /// Attempts to write as many elements as fit from <paramref name="source"/> in a single contiguous
    /// or wrapped batch copy with one release fence. Must only be called by the single producer.
    /// </summary>
    /// <param name="source">The source span of elements to enqueue.</param>
    /// <returns>The number of elements written (<c>0..source.Length</c>).</returns>
    public int TryWrite(ReadOnlySpan<T> source)
    {
        if (source.IsEmpty)
        {
            return 0;
        }

        long tail = _producer.Index;
        long available = _capacity - (tail - _producer.CachedPeer);
        if (available < source.Length)
        {
            long head = Volatile.Read(ref _consumer.Index);
            _producer.CachedPeer = head;
            available = _capacity - (tail - head);
            if (available <= 0)
            {
                return 0;
            }
        }

        int toWrite = source.Length <= available ? source.Length : checked((int)available);
        int startIndex = checked((int)(tail & _mask));
        int firstPart = Math.Min(toWrite, _capacity - startIndex);

        source[..firstPart].CopyTo(_buffer.AsSpan(startIndex, firstPart));
        int secondPart = toWrite - firstPart;
        if (secondPart > 0)
        {
            source.Slice(firstPart, secondPart).CopyTo(_buffer.AsSpan(0, secondPart));
        }

        Volatile.Write(ref _producer.Index, tail + toWrite);
        return toWrite;
    }

    /// <summary>
    /// Attempts to read and remove the oldest element without blocking or allocating.
    /// Must only be called by the single consumer.
    /// </summary>
    /// <param name="item">When this method returns <see langword="true"/>, the dequeued element.</param>
    /// <returns><see langword="true"/> if an element was read; <see langword="false"/> if the buffer is empty.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead([MaybeNullWhen(false)] out T item)
    {
        long head = _consumer.Index;
        if (_consumer.CachedPeer - head <= 0)
        {
            long tail = Volatile.Read(ref _producer.Index);
            _consumer.CachedPeer = tail;
            if (tail - head <= 0)
            {
                item = default;
                return false;
            }
        }

        int idx = checked((int)(head & _mask));
        item = _buffer[idx];
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Array.Clear(_buffer, idx, 1);
        }

        Volatile.Write(ref _consumer.Index, head + 1);
        return true;
    }

    /// <summary>
    /// Attempts to read up to <paramref name="destination"/>.Length elements in a single contiguous
    /// or wrapped batch copy with one release fence. Must only be called by the single consumer.
    /// </summary>
    /// <param name="destination">The destination span to copy dequeued elements into.</param>
    /// <returns>The number of elements read (<c>0..destination.Length</c>).</returns>
    public int TryRead(Span<T> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        long head = _consumer.Index;
        long available = _consumer.CachedPeer - head;
        if (available < destination.Length)
        {
            long tail = Volatile.Read(ref _producer.Index);
            _consumer.CachedPeer = tail;
            available = tail - head;
            if (available <= 0)
            {
                return 0;
            }
        }

        int toRead = destination.Length <= available ? destination.Length : checked((int)available);
        int startIndex = checked((int)(head & _mask));
        int firstPart = Math.Min(toRead, _capacity - startIndex);

        Span<T> firstSpan = _buffer.AsSpan(startIndex, firstPart);
        firstSpan.CopyTo(destination[..firstPart]);
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            firstSpan.Clear();
        }

        int secondPart = toRead - firstPart;
        if (secondPart > 0)
        {
            Span<T> secondSpan = _buffer.AsSpan(0, secondPart);
            secondSpan.CopyTo(destination.Slice(firstPart, secondPart));
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                secondSpan.Clear();
            }
        }

        Volatile.Write(ref _consumer.Index, head + toRead);
        return toRead;
    }

    /// <summary>
    /// Attempts to inspect the oldest element without removing it. Must only be called by the single consumer.
    /// </summary>
    /// <param name="item">When this method returns <see langword="true"/>, the oldest element.</param>
    /// <returns><see langword="true"/> if an element is available; <see langword="false"/> if empty.</returns>
    public bool TryPeek([MaybeNullWhen(false)] out T item)
    {
        long head = _consumer.Index;
        if (_consumer.CachedPeer - head <= 0)
        {
            long tail = Volatile.Read(ref _producer.Index);
            _consumer.CachedPeer = tail;
            if (tail - head <= 0)
            {
                item = default;
                return false;
            }
        }

        item = _buffer[checked((int)(head & _mask))];
        return true;
    }
}

// 128-byte leading and trailing padding guarantees Index & CachedPeer occupy their own
// cache line on both 64-byte (x86_64) and 128-byte (ARM64) CPUs with zero false sharing
// against neighboring SpscRingBuffer header fields or the peer cursor.
[StructLayout(LayoutKind.Explicit, Size = 272)]
internal struct SpscPaddedCursor
{
    [FieldOffset(128)]
    public long Index;

    [FieldOffset(136)]
    public long CachedPeer;
}

/// <summary>
/// The write-only producer endpoint of a split <see cref="SpscRingBuffer{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public sealed class SpscProducer<T>
{
    private readonly SpscRingBuffer<T> _ring;

    internal SpscRingBuffer<T> Ring => _ring;

    internal SpscProducer(SpscRingBuffer<T> ring)
    {
        _ring = ring;
    }

    /// <summary>Gets the ring buffer's fixed capacity.</summary>
    public int Capacity => _ring.Capacity;

    /// <summary>Gets the approximate number of buffered elements.</summary>
    public int Count => _ring.Count;

    /// <summary>Gets a value indicating whether the buffer currently appears full.</summary>
    public bool IsFull => _ring.IsFull;

    /// <summary>Attempts to enqueue a single element without blocking or allocating.</summary>
    /// <param name="item">The element to enqueue.</param>
    /// <returns><see langword="true"/> if enqueued; <see langword="false"/> if full.</returns>
    public bool TryWrite(in T item) => _ring.TryWrite(in item);

    /// <summary>Attempts to enqueue a batch of elements from <paramref name="source"/>.</summary>
    /// <param name="source">The elements to enqueue.</param>
    /// <returns>The number of elements written.</returns>
    public int TryWrite(ReadOnlySpan<T> source) => _ring.TryWrite(source);
}

/// <summary>
/// The read-only consumer endpoint of a split <see cref="SpscRingBuffer{T}"/>.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public sealed class SpscConsumer<T>
{
    private readonly SpscRingBuffer<T> _ring;

    internal SpscConsumer(SpscRingBuffer<T> ring)
    {
        _ring = ring;
    }

    /// <summary>Gets the ring buffer's fixed capacity.</summary>
    public int Capacity => _ring.Capacity;

    /// <summary>Gets the approximate number of buffered elements.</summary>
    public int Count => _ring.Count;

    /// <summary>Gets a value indicating whether the buffer currently appears empty.</summary>
    public bool IsEmpty => _ring.IsEmpty;

    /// <summary>Attempts to dequeue a single element without blocking or allocating.</summary>
    /// <param name="item">When this method returns <see langword="true"/>, the dequeued element.</param>
    /// <returns><see langword="true"/> if dequeued; <see langword="false"/> if empty.</returns>
    public bool TryRead([MaybeNullWhen(false)] out T item) => _ring.TryRead(out item);

    /// <summary>Attempts to dequeue a batch of elements into <paramref name="destination"/>.</summary>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of elements read.</returns>
    public int TryRead(Span<T> destination) => _ring.TryRead(destination);

    /// <summary>Attempts to inspect the oldest element without removing it.</summary>
    /// <param name="item">When this method returns <see langword="true"/>, the oldest element.</param>
    /// <returns><see langword="true"/> if available; <see langword="false"/> if empty.</returns>
    public bool TryPeek([MaybeNullWhen(false)] out T item) => _ring.TryPeek(out item);
}
