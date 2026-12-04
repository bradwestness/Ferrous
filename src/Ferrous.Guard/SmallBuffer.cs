using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// A stack-allocated growable buffer (Rust's <c>SmallVec</c> pattern) that writes into an initial
/// caller-provided <see cref="Span{T}"/> (typically <c>stackalloc</c>) and transparently spills to
/// <see cref="ArrayPool{T}"/> only when capacity is exceeded.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[MustUse("A SmallBuffer must be bound to a `using var` declaration so any pooled overflow buffer is returned on scope exit.")]
public ref struct SmallBuffer<T> : IDisposable
{
    private const int DefaultMinimumCapacity = 16;

    private const byte ClearModeAuto = 0;
    private const byte ClearModeFalse = 1;
    private const byte ClearModeTrue = 2;

    private Span<T> _buffer;
    private T[]? _rentedArray;
    private ArrayPool<T>? _pool;
    private readonly byte _clearMode;
    private int _count;

    /// <summary>
    /// Initializes a <see cref="SmallBuffer{T}"/> backed by <paramref name="initialBuffer"/> (commonly <c>stackalloc</c>).
    /// No heap allocation occurs unless growth exceeds <paramref name="initialBuffer"/>'s length.
    /// </summary>
    /// <param name="initialBuffer">The initial inline/stack buffer.</param>
    /// <param name="pool">The pool used if the buffer spills to the heap, or <see langword="null"/> for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">
    /// Whether to clear any pooled array before returning it. Defaults to
    /// <see cref="RuntimeHelpers.IsReferenceOrContainsReferences{T}"/>.
    /// </param>
    public SmallBuffer(Span<T> initialBuffer, ArrayPool<T>? pool = null, bool? clearOnReturn = null)
    {
        _buffer = initialBuffer;
        _rentedArray = null;
        _pool = pool ?? ArrayPool<T>.Shared;
        _clearMode = EncodeClearMode(clearOnReturn);
        _count = 0;
    }

    /// <summary>
    /// Initializes a <see cref="SmallBuffer{T}"/> with an initial pooled capacity (useful for reference types
    /// where <c>stackalloc</c> is not permitted).
    /// </summary>
    /// <param name="initialCapacity">The initial capacity to rent from <paramref name="pool"/>.</param>
    /// <param name="pool">The array pool to rent from, or <see langword="null"/> for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">
    /// Whether to clear any pooled array before returning it. Defaults to
    /// <see cref="RuntimeHelpers.IsReferenceOrContainsReferences{T}"/>.
    /// </param>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.ArrayPoolLifecycleViolation, Justification = "Rented array ownership is transferred to this RAII ref struct and returned in Dispose() or Grow().")]
    public SmallBuffer(int initialCapacity, ArrayPool<T>? pool = null, bool? clearOnReturn = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        ArrayPool<T> targetPool = pool ?? ArrayPool<T>.Shared;
        _pool = targetPool;
        _clearMode = EncodeClearMode(clearOnReturn);
        _count = 0;

        if (initialCapacity > 0)
        {
            _rentedArray = targetPool.Rent(initialCapacity);
            _buffer = _rentedArray;
        }
        else
        {
            _rentedArray = null;
            _buffer = Span<T>.Empty;
        }
    }

    /// <summary>Gets the number of elements currently written to the buffer.</summary>
    public readonly int Count => _count;

    /// <summary>Gets the current total capacity before the next growth spill.</summary>
    public readonly int Capacity => _buffer.Length;

    /// <summary>Gets a value indicating whether the buffer currently contains zero elements.</summary>
    public readonly bool IsEmpty => _count == 0;

    /// <summary>Gets a value indicating whether the buffer has spilled to an <see cref="ArrayPool{T}"/> array.</summary>
    public readonly bool IsPooled => _rentedArray is not null;

    /// <summary>Gets a writable <see cref="Span{T}"/> of the elements written so far.</summary>
    public readonly Span<T> WrittenSpan => _buffer[.._count];

    /// <summary>Gets a <see cref="ReadOnlySpan{T}"/> of the elements written so far.</summary>
    public readonly ReadOnlySpan<T> WrittenReadOnlySpan => _buffer[.._count];

    /// <summary>Gets a reference to the written element at <paramref name="index"/>.</summary>
    /// <param name="index">The zero-based element index.</param>
    public readonly ref T this[int index] => ref _buffer[.._count][index];

    /// <summary>Appends a single <paramref name="item"/> to the buffer, spilling to the pool if necessary.</summary>
    /// <param name="item">The element to append.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        int count = _count;
        if (count < _buffer.Length)
        {
            _buffer[count] = item;
            _count = count + 1;
            return;
        }

        GrowAndAdd(item);
    }

    /// <summary>Appends all elements from <paramref name="items"/> to the buffer.</summary>
    /// <param name="items">The elements to append.</param>
    public void AddRange(scoped ReadOnlySpan<T> items)
    {
        if (items.IsEmpty)
        {
            return;
        }

        int required = checked(_count + items.Length);
        if (required > _buffer.Length)
        {
            GrowAndAppend(items, required);
            return;
        }

        items.CopyTo(_buffer[_count..]);
        _count = required;
    }

    /// <summary>
    /// Advances the written length by <paramref name="length"/> and returns the newly reserved writable slice.
    /// </summary>
    /// <param name="length">The number of elements to reserve.</param>
    /// <returns>A writable <see cref="Span{T}"/> of length <paramref name="length"/>.</returns>
    public Span<T> AppendSpan(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return Span<T>.Empty;
        }

        int start = _count;
        EnsureCapacity(checked(start + length));
        _count = start + length;
        return _buffer.Slice(start, length);
    }

    /// <summary>Removes and returns the last written element, or <see langword="false"/> if empty.</summary>
    /// <param name="item">The removed element when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if an element was removed; otherwise <see langword="false"/>.</returns>
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.NullForgivingOperator, Justification = "Clearing vacated reference slot requires default! to prevent GC retention.")]
    public bool TryPop([MaybeNullWhen(false)] out T item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        int lastIndex = _count - 1;
        item = _buffer[lastIndex];
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _buffer[lastIndex] = default!;
        }

        _count = lastIndex;
        return true;
    }

    /// <summary>Resets <see cref="Count"/> to zero while retaining current buffer capacity.</summary>
    public void Clear()
    {
        if (_count > 0 && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _buffer[.._count].Clear();
        }

        _count = 0;
    }

    /// <summary>Ensures the buffer can hold at least <paramref name="capacity"/> elements without further resizing.</summary>
    /// <param name="capacity">The minimum required capacity.</param>
    public void EnsureCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        if (capacity > _buffer.Length)
        {
            Grow(capacity);
        }
    }

    /// <summary>Copies the written elements into a new exact-sized array.</summary>
    /// <returns>A newly allocated array containing the written elements, or an empty array if <see cref="Count"/> is zero.</returns>
    public readonly T[] ToArray()
    {
        return _count == 0 ? [] : _buffer[.._count].ToArray();
    }

    /// <summary>
    /// Returns any pooled overflow array to its <see cref="ArrayPool{T}"/>.
    /// Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        T[]? rented = _rentedArray;
        ArrayPool<T>? pool = _pool;
        _rentedArray = null;
        _buffer = Span<T>.Empty;
        _count = 0;

        if (rented is not null && pool is not null)
        {
            pool.Return(rented, ShouldClearOnReturn);
        }
    }

    private readonly bool ShouldClearOnReturn
    {
        get => _clearMode == ClearModeAuto
            ? RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            : _clearMode == ClearModeTrue;
    }

    private static byte EncodeClearMode(bool? clearOnReturn)
    {
        return clearOnReturn switch
        {
            null => ClearModeAuto,
            false => ClearModeFalse,
            true => ClearModeTrue,
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowAndAdd(T item)
    {
        Grow(checked(_count + 1));
        _buffer[_count] = item;
        _count++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.ArrayPoolLifecycleViolation, Justification = "Old rented array is returned only after both existing elements and potentially self-aliasing items are copied into the new array.")]
    private void GrowAndAppend(scoped ReadOnlySpan<T> items, int requiredCapacity)
    {
        ArrayPool<T> pool = _pool ?? ArrayPool<T>.Shared;
        _pool = pool;

        long doubled = _buffer.Length == 0 ? DefaultMinimumCapacity : (long)_buffer.Length * 2;
        int nextCapacity = checked((int)Math.Max(requiredCapacity, Math.Min(doubled, Array.MaxLength)));

        T[] next = pool.Rent(nextCapacity);
        _buffer[.._count].CopyTo(next);
        items.CopyTo(next.AsSpan(_count));

        T[]? previous = _rentedArray;
        _rentedArray = next;
        _buffer = next;
        _count = requiredCapacity;

        if (previous is not null)
        {
            pool.Return(previous, ShouldClearOnReturn);
        }
    }

    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.ArrayPoolLifecycleViolation, Justification = "Old rented array is returned after copying; new rented array ownership is held until Grow() or Dispose().")]
    private void Grow(int requiredCapacity)
    {
        ArrayPool<T> pool = _pool ?? ArrayPool<T>.Shared;
        _pool = pool;

        long doubled = _buffer.Length == 0 ? DefaultMinimumCapacity : (long)_buffer.Length * 2;
        int nextCapacity = checked((int)Math.Max(requiredCapacity, Math.Min(doubled, Array.MaxLength)));

        T[] next = pool.Rent(nextCapacity);
        _buffer[.._count].CopyTo(next);

        T[]? previous = _rentedArray;
        _rentedArray = next;
        _buffer = next;

        if (previous is not null)
        {
            pool.Return(previous, ShouldClearOnReturn);
        }
    }
}
