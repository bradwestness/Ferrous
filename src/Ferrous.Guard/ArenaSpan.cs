using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// A generational handle pointing to a contiguous typed slice of unmanaged <typeparamref name="T"/>
/// elements stored inside a <see cref="NativeArena"/>.
/// Because <see cref="ArenaSpan{T}"/> is itself <see langword="unmanaged"/> and carries the arena's
/// generation counter, it can be stored inside off-heap structures without GC tracking, sliced in O(1),
/// and resolved via <see cref="NativeArena.GetSpan{T}(ArenaSpan{T})"/> or
/// <see cref="NativeArena.GetReadOnlySpan{T}(ArenaSpan{T})"/> with stale-handle rejection after
/// <see cref="NativeArena.Reset"/> or <see cref="NativeArena.Dispose"/>.
/// </summary>
/// <typeparam name="T">The unmanaged element type stored in this slice.</typeparam>
public readonly struct ArenaSpan<T> : IEquatable<ArenaSpan<T>>
    where T : unmanaged
{
    internal ArenaSpan(ulong arenaId, ulong generation, nuint offset, int length)
    {
        ArenaId = arenaId;
        Generation = generation;
        Offset = offset;
        Length = length;
    }

    /// <summary>Gets the unique identifier of the owning <see cref="NativeArena"/> (0 for <see langword="default"/>).</summary>
    public ulong ArenaId { get; }

    /// <summary>Gets the arena generation that minted this slice (0 for <see langword="default"/>).</summary>
    public ulong Generation { get; }

    /// <summary>Gets the byte offset within the owning <see cref="NativeArena"/>.</summary>
    public nuint Offset { get; }

    /// <summary>Gets the number of <typeparamref name="T"/> elements in this slice.</summary>
    public int Length { get; }

    /// <summary>Gets a value indicating whether this slice is the uninitialized <see langword="default"/> value.</summary>
    public bool IsNull => ArenaId == 0 || Generation == 0;

    /// <summary>Gets a value indicating whether this slice contains zero elements.</summary>
    public bool IsEmpty => Length == 0;

    /// <summary>
    /// Forms a sub-slice starting at element index <paramref name="start"/> through the end of this slice.
    /// Preserves <see cref="ArenaId"/> and <see cref="Generation"/>.
    /// </summary>
    /// <param name="start">The zero-based starting element index.</param>
    /// <returns>A sub-slice covering elements <c>[start, Length)</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="start"/> is outside <c>[0, Length]</c>.</exception>
    public ArenaSpan<T> Slice(int start)
    {
        if (start < 0 || start > Length)
        {
            throw new ArgumentOutOfRangeException(nameof(start), "Start index lies outside the ArenaSpan bounds.");
        }

        return Slice(start, Length - start);
    }

    /// <summary>
    /// Forms a sub-slice of <paramref name="length"/> elements starting at element index <paramref name="start"/>.
    /// Preserves <see cref="ArenaId"/> and <see cref="Generation"/>.
    /// </summary>
    /// <param name="start">The zero-based starting element index.</param>
    /// <param name="length">The number of elements in the sub-slice.</param>
    /// <returns>A sub-slice covering elements <c>[start, start + length)</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if <paramref name="start"/> or <paramref name="length"/> is negative or exceeds <see cref="Length"/>.
    /// </exception>
    public ArenaSpan<T> Slice(int start, int length)
    {
        if (start < 0 || length < 0 || start > Length || length > Length - start)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Requested sub-slice lies outside the ArenaSpan bounds.");
        }

        if (IsNull)
        {
            return default;
        }

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint elemSize = checked((nuint)Unsafe.SizeOf<T>());
        nuint byteDelta = checked((nuint)start * elemSize);
        nuint subOffset = checked(Offset + byteDelta);
        return new ArenaSpan<T>(ArenaId, Generation, subOffset, length);
    }

    /// <summary>
    /// Returns a generational <see cref="ArenaRef{T}"/> handle to the element at <paramref name="index"/>.
    /// </summary>
    /// <param name="index">The zero-based element index.</param>
    /// <returns>A generational <see cref="ArenaRef{T}"/> handle to the element.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if this slice is null or <paramref name="index"/> is outside <c>[0, Length)</c>.
    /// </exception>
    public ArenaRef<T> ElementAt(int index)
    {
        if (IsNull || index < 0 || index >= Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Element index lies outside the ArenaSpan bounds.");
        }

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint elemSize = checked((nuint)Unsafe.SizeOf<T>());
        nuint byteOffset = checked(Offset + ((nuint)index * elemSize));
        return new ArenaRef<T>(ArenaId, Generation, byteOffset);
    }

    /// <inheritdoc />
    public bool Equals(ArenaSpan<T> other)
    {
        return ArenaId == other.ArenaId
            && Generation == other.Generation
            && Offset == other.Offset
            && Length == other.Length;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is ArenaSpan<T> other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(ArenaId, Generation, Offset, Length);
    }

    /// <summary>Compares two typed arena slices for equality.</summary>
    public static bool operator ==(ArenaSpan<T> left, ArenaSpan<T> right) => left.Equals(right);

    /// <summary>Compares two typed arena slices for inequality.</summary>
    public static bool operator !=(ArenaSpan<T> left, ArenaSpan<T> right) => !left.Equals(right);
}
