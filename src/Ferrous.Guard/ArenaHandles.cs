namespace Ferrous.Guard;

/// <summary>
/// A generational handle pointing to a typed unmanaged value stored inside a <see cref="NativeArena"/>.
/// Because <see cref="ArenaRef{T}"/> is itself <see langword="unmanaged"/> and carries the arena's
/// generation counter, it can be stored inside off-heap structures without GC tracking, and stale
/// handles from before <see cref="NativeArena.Reset"/> or <see cref="NativeArena.Dispose"/> are rejected
/// at dereference time.
/// </summary>
/// <typeparam name="T">The unmanaged value type stored at this handle's offset.</typeparam>
public readonly struct ArenaRef<T> : IEquatable<ArenaRef<T>>
    where T : unmanaged
{
    internal ArenaRef(ulong arenaId, ulong generation, nuint offset)
    {
        ArenaId = arenaId;
        Generation = generation;
        Offset = offset;
    }

    /// <summary>Gets the unique identifier of the owning <see cref="NativeArena"/> (0 for <see langword="default"/>).</summary>
    public ulong ArenaId { get; }

    /// <summary>Gets the arena generation that minted this handle (0 for <see langword="default"/>).</summary>
    public ulong Generation { get; }

    /// <summary>Gets the byte offset within the owning <see cref="NativeArena"/>.</summary>
    public nuint Offset { get; }

    /// <summary>Gets a value indicating whether this handle is the uninitialized <see langword="default"/> value.</summary>
    public bool IsNull => ArenaId == 0 || Generation == 0;

    /// <inheritdoc />
    public bool Equals(ArenaRef<T> other)
    {
        return ArenaId == other.ArenaId && Generation == other.Generation && Offset == other.Offset;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is ArenaRef<T> other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(ArenaId, Generation, Offset);
    }

    /// <summary>Compares two handles for equality.</summary>
    public static bool operator ==(ArenaRef<T> left, ArenaRef<T> right) => left.Equals(right);

    /// <summary>Compares two handles for inequality.</summary>
    public static bool operator !=(ArenaRef<T> left, ArenaRef<T> right) => !left.Equals(right);
}

/// <summary>
/// A generational handle pointing to a contiguous byte slice stored inside a <see cref="NativeArena"/>.
/// Stale slices from before <see cref="NativeArena.Reset"/> or <see cref="NativeArena.Dispose"/> are
/// rejected when resolved via <see cref="NativeArena.GetSpan"/> or <see cref="NativeArena.GetReadOnlySpan"/>.
/// </summary>
public readonly struct ArenaSlice : IEquatable<ArenaSlice>
{
    internal ArenaSlice(ulong arenaId, ulong generation, nuint offset, int length)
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

    /// <summary>Gets the byte length of this slice.</summary>
    public int Length { get; }

    /// <summary>Gets a value indicating whether this slice is the uninitialized <see langword="default"/> value.</summary>
    public bool IsNull => ArenaId == 0 || Generation == 0;

    /// <summary>Gets a value indicating whether this slice has zero length.</summary>
    public bool IsEmpty => Length == 0;

    /// <inheritdoc />
    public bool Equals(ArenaSlice other)
    {
        return ArenaId == other.ArenaId && Generation == other.Generation && Offset == other.Offset && Length == other.Length;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is ArenaSlice other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(ArenaId, Generation, Offset, Length);
    }

    /// <summary>Compares two slices for equality.</summary>
    public static bool operator ==(ArenaSlice left, ArenaSlice right) => left.Equals(right);

    /// <summary>Compares two slices for inequality.</summary>
    public static bool operator !=(ArenaSlice left, ArenaSlice right) => !left.Equals(right);
}
