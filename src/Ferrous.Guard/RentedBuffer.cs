using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// Factory methods for creating zero-allocation RAII pooled buffers (<see cref="RentedBuffer{T}"/>).
/// </summary>
public static class RentedBuffer
{
    /// <summary>
    /// Rents a buffer of exact logical <paramref name="length"/> from <paramref name="pool"/>
    /// (defaulting to <see cref="ArrayPool{T}.Shared"/>).
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="length">The exact number of elements required.</param>
    /// <param name="pool">The array pool to rent from, or <see langword="null"/> for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">
    /// Whether to clear the buffer before returning it to the pool. Defaults to
    /// <see cref="RuntimeHelpers.IsReferenceOrContainsReferences{T}"/>.
    /// </param>
    /// <returns>A stack-allocated RAII <see cref="RentedBuffer{T}"/> that must be disposed.</returns>
    [MustUse("A RentedBuffer must be bound to a `using var` declaration so the rented array is returned to the pool on scope exit.")]
    public static RentedBuffer<T> Rent<T>(int length, ArrayPool<T>? pool = null, bool? clearOnReturn = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return default;
        }

        ArrayPool<T> targetPool = pool ?? ArrayPool<T>.Shared;
        bool shouldClear = clearOnReturn ?? RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        return new RentedBuffer<T>(targetPool, length, shouldClear);
    }

    /// <summary>
    /// Rents a buffer of exact logical <paramref name="length"/> and clears its elements to default values before returning.
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="length">The exact number of elements required.</param>
    /// <param name="pool">The array pool to rent from, or <see langword="null"/> for <see cref="ArrayPool{T}.Shared"/>.</param>
    /// <param name="clearOnReturn">
    /// Whether to clear the buffer before returning it to the pool. Defaults to
    /// <see cref="RuntimeHelpers.IsReferenceOrContainsReferences{T}"/>.
    /// </param>
    /// <returns>A zero-initialized, stack-allocated RAII <see cref="RentedBuffer{T}"/> that must be disposed.</returns>
    [MustUse("A RentedBuffer must be bound to a `using var` declaration so the rented array is returned to the pool on scope exit.")]
    public static RentedBuffer<T> RentCleared<T>(int length, ArrayPool<T>? pool = null, bool? clearOnReturn = null)
    {
        RentedBuffer<T> buffer = Rent(length, pool, clearOnReturn);
        buffer.Clear();
        return buffer;
    }
}

/// <summary>
/// A stack-allocated RAII wrapper around an <see cref="ArrayPool{T}"/> rental that exposes an exact-length
/// <see cref="Span"/>, automatically clears reference-containing elements on disposal, and prevents double-return.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[MustUse("A RentedBuffer must be bound to a `using var` declaration so the rented array is returned to the pool on scope exit.")]
public ref struct RentedBuffer<T> : IDisposable
{
    private T[]? _array;
    private ArrayPool<T>? _pool;
    private int _length;
    private readonly bool _clearOnReturn;

    [SuppressMessage("Ferrous.Pedantic", FerrousDiagnostics.ArrayPoolLifecycleViolation, Justification = "Rented array ownership is transferred to this RAII ref struct and returned in Dispose().")]
    internal RentedBuffer(ArrayPool<T> pool, int length, bool clearOnReturn)
    {
        _pool = pool;
        _array = pool.Rent(length);
        _length = length;
        _clearOnReturn = clearOnReturn;
    }

    /// <summary>Gets the exact logical length requested when renting this buffer.</summary>
    public readonly int Length => _length;

    /// <summary>Gets a value indicating whether this buffer has zero length or has been disposed.</summary>
    public readonly bool IsEmpty => _length == 0;

    /// <summary>Gets a writable <see cref="Span{T}"/> sliced to the exact requested <see cref="Length"/>.</summary>
    public readonly Span<T> Span => _array is null ? Span<T>.Empty : _array.AsSpan(0, _length);

    /// <summary>Gets a <see cref="ReadOnlySpan{T}"/> sliced to the exact requested <see cref="Length"/>.</summary>
    public readonly ReadOnlySpan<T> ReadOnlySpan => _array is null ? ReadOnlySpan<T>.Empty : _array.AsSpan(0, _length);

    /// <summary>Gets a reference to the element at <paramref name="index"/> within the logical slice.</summary>
    /// <param name="index">The zero-based element index.</param>
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>Clears all elements in the logical <see cref="Span"/> to their default values.</summary>
    public readonly void Clear() => Span.Clear();

    /// <summary>
    /// Returns the underlying pooled array to its <see cref="ArrayPool{T}"/> if still rented.
    /// Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        T[]? array = _array;
        ArrayPool<T>? pool = _pool;
        _array = null;
        _pool = null;
        _length = 0;

        if (array is not null && pool is not null)
        {
            pool.Return(array, _clearOnReturn);
        }
    }
}
