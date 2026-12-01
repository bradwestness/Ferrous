using System.Runtime.CompilerServices;

namespace Ferrous.Guard;

/// <summary>
/// Zero-allocation ownership-transfer memory helpers inspired by Rust's <c>std::mem</c>
/// (<c>take</c>, <c>replace</c>, <c>swap</c>).
/// </summary>
public static class Mem
{
    /// <summary>
    /// Moves <paramref name="value"/> into <paramref name="destination"/>, returning the previous value
    /// (Rust's <c>std::mem::replace</c>).
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="destination">The target location to overwrite.</param>
    /// <param name="value">The replacement value.</param>
    /// <returns>The value previously stored in <paramref name="destination"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Replace<T>(ref T destination, T value)
    {
        T previous = destination;
        destination = value;
        return previous;
    }

    /// <summary>
    /// Replaces <paramref name="destination"/> with <see langword="default"/> and returns the previous value
    /// (Rust's <c>std::mem::take</c>). Useful in <c>Dispose()</c> and state transitions to prevent double-use.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="destination">The target location to clear and extract from.</param>
    /// <returns>The value previously stored in <paramref name="destination"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T? Take<T>(ref T? destination)
    {
        T? previous = destination;
        destination = default;
        return previous;
    }

    /// <summary>
    /// Swaps the values stored at <paramref name="left"/> and <paramref name="right"/> without allocating
    /// (Rust's <c>std::mem::swap</c>).
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="left">The first location.</param>
    /// <param name="right">The second location.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Swap<T>(ref T left, ref T right) => (left, right) = (right, left);
}
