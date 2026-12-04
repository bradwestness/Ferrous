using System.Runtime.InteropServices;

namespace Ferrous.Guard;

/// <summary>
/// A ref-counted, generation-guarded read pin over a cached off-heap block inside a
/// <see cref="NativeSlabCache{TKey}"/>. Marked <see cref="MustUseAttribute"/> so <c>FE0205</c>
/// forbids copying the pin by value and <c>FE0419</c>/<c>FE0434</c> enforce disposal.
/// </summary>
/// <remarks>
/// While a <see cref="SlabCachePin"/> is held, the underlying off-heap block cannot be overwritten by
/// concurrent eviction, key updates, <see cref="NativeSlabCache{TKey}.Clear"/>, or
/// <see cref="NativeSlabCache{TKey}.Dispose"/>—guaranteeing zero-copy, tear-free
/// <see cref="ReadOnlySpan{T}"/> access. Even if a caller suppresses <c>FE0205</c> and disposes a
/// copied pin twice while sibling readers still pin the same block, per-pin bitmask tracking prevents
/// premature unpinning.
/// </remarks>
[MustUse("Bind SlabCachePin to a 'using var' declaration so the off-heap block is unpinned on scope exit.")]
public struct SlabCachePin : IDisposable
{
    private INativeSlabCacheOwner? _owner;
    private readonly int _slotIndex;
    private readonly ulong _generation;
    private readonly ulong _pinMask;
    private readonly ulong _overflowToken;
    private readonly int _payloadLength;

    internal SlabCachePin(
        INativeSlabCacheOwner owner,
        int slotIndex,
        ulong generation,
        ulong pinMask,
        ulong overflowToken,
        int payloadLength)
    {
        _owner = owner;
        _slotIndex = slotIndex;
        _generation = generation;
        _pinMask = pinMask;
        _overflowToken = overflowToken;
        _payloadLength = payloadLength;
    }

    /// <summary>Gets the byte length of the pinned payload, or 0 if disposed or invalid.</summary>
    public readonly int Length => _owner is { } owner && owner.IsPinValid(_slotIndex, _generation, _pinMask, _overflowToken) ? _payloadLength : 0;

    /// <summary>Gets a value indicating whether this pin currently holds an active reference to a cached block.</summary>
    public readonly bool IsValid => _owner is { } owner && owner.IsPinValid(_slotIndex, _generation, _pinMask, _overflowToken);

    /// <summary>Gets a zero-copy <see cref="ReadOnlySpan{T}"/> over the pinned off-heap payload bytes.</summary>
    /// <remarks>
    /// Do not retain or access the returned <see cref="ReadOnlySpan{T}"/> after calling <see cref="Dispose"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown if this pin has been disposed or is invalid.</exception>
    public readonly ReadOnlySpan<byte> Span
    {
        get
        {
            INativeSlabCacheOwner? owner = _owner;
            ObjectDisposedException.ThrowIf(owner is null, typeof(SlabCachePin));
            return owner.GetPinnedSpan(_slotIndex, _generation, _pinMask, _overflowToken, _payloadLength);
        }
    }

    /// <summary>Reinterprets the pinned off-heap payload as a typed <see cref="ReadOnlySpan{T}"/> of unmanaged values.</summary>
    /// <typeparam name="T">The unmanaged element type.</typeparam>
    /// <returns>A typed <see cref="ReadOnlySpan{T}"/> over the pinned bytes.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this pin has been disposed or is invalid.</exception>
    public readonly ReadOnlySpan<T> AsSpan<T>()
        where T : unmanaged
    {
        // SAFETY: Span is validated pinned and live; MemoryMarshal.Cast enforces element-size alignment safely.
        return MemoryMarshal.Cast<byte, T>(Span);
    }

    /// <summary>
    /// Releases this read pin on the underlying off-heap block. Subsequent or stale-copy calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        INativeSlabCacheOwner? owner = _owner;
        _owner = null;
        if (owner is not null)
        {
            owner.Unpin(_slotIndex, _generation, _pinMask, _overflowToken);
        }
    }
}

internal interface INativeSlabCacheOwner
{
    bool IsPinValid(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken);

    ReadOnlySpan<byte> GetPinnedSpan(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken, int payloadLength);

    void Unpin(int slotIndex, ulong generation, ulong pinMask, ulong overflowToken);
}
