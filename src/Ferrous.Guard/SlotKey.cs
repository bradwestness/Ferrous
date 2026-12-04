namespace Ferrous.Guard;

/// <summary>
/// A generational handle returned by <see cref="SlotMap{T}.Insert"/> that uniquely identifies an
/// entry by owning map ID, slot index, and monotonic per-slot generation.
/// </summary>
/// <remarks>
/// Stale keys from removed slots, cleared maps, or a different <see cref="SlotMap{T}"/> instance
/// fail validation instead of silently aliasing newly inserted values.
/// </remarks>
public readonly struct SlotKey : IEquatable<SlotKey>
{
    internal SlotKey(ulong mapId, int index, ulong generation)
    {
        MapId = mapId;
        Index = index;
        Generation = generation;
    }

    /// <summary>Gets the process-unique identifier of the owning <see cref="SlotMap{T}"/> (0 for <see langword="default"/>).</summary>
    public ulong MapId { get; }

    /// <summary>Gets the zero-based slot index within the owning <see cref="SlotMap{T}"/>.</summary>
    public int Index { get; }

    /// <summary>Gets the per-slot generation counter that minted this key (0 for <see langword="default"/>).</summary>
    public ulong Generation { get; }

    /// <summary>Gets a value indicating whether this key is the uninitialized <see langword="default"/> value.</summary>
    public bool IsNull => MapId == 0 || Generation == 0;

    /// <inheritdoc />
    public bool Equals(SlotKey other)
    {
        return MapId == other.MapId && Index == other.Index && Generation == other.Generation;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is SlotKey other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(MapId, Index, Generation);
    }

    /// <summary>Compares two slot keys for equality.</summary>
    public static bool operator ==(SlotKey left, SlotKey right) => left.Equals(right);

    /// <summary>Compares two slot keys for inequality.</summary>
    public static bool operator !=(SlotKey left, SlotKey right) => !left.Equals(right);
}

internal static class SlotMapIdentity
{
    private static ulong _nextMapId;

    internal static ulong Next() => Interlocked.Increment(ref _nextMapId);
}
