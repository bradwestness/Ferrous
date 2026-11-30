using System.Numerics;
using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// Zero-allocation Rust-inspired checked and saturating integer arithmetic helpers.
/// Checked operations return <see cref="Option{T}.None"/> on overflow or division by zero;
/// saturating operations clamp to <see cref="IMinMaxValue{TSelf}.MinValue"/> or
/// <see cref="IMinMaxValue{TSelf}.MaxValue"/>.
/// </summary>
public static class CheckedMath
{
    /// <summary>
    /// Adds two integers, returning <see cref="Option{T}.None"/> on arithmetic overflow.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> CheckedAdd<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (right > T.Zero && left > T.MaxValue - right)
        {
            return Option<T>.None;
        }

        if (right < T.Zero && left < T.MinValue - right)
        {
            return Option<T>.None;
        }

        return Option<T>.Some(unchecked(left + right));
    }

    /// <summary>
    /// Subtracts <paramref name="right"/> from <paramref name="left"/>, returning <see cref="Option{T}.None"/> on overflow.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> CheckedSub<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (right < T.Zero && left > T.MaxValue + right)
        {
            return Option<T>.None;
        }

        if (right > T.Zero && left < T.MinValue + right)
        {
            return Option<T>.None;
        }

        return Option<T>.Some(unchecked(left - right));
    }

    /// <summary>
    /// Multiplies two integers, returning <see cref="Option{T}.None"/> on arithmetic overflow.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> CheckedMul<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (left == T.Zero || right == T.Zero)
        {
            return Option<T>.Some(T.Zero);
        }

        T product = unchecked(left * right);
        if ((left == T.MinValue && right == -T.One) || (right == T.MinValue && left == -T.One))
        {
            return Option<T>.None;
        }

        return product / left == right
            ? Option<T>.Some(product)
            : Option<T>.None;
    }

    /// <summary>
    /// Divides <paramref name="left"/> by <paramref name="right"/>, returning <see cref="Option{T}.None"/>
    /// on division by zero or signed minimum-value overflow (<c>MinValue / -1</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Option<T> CheckedDiv<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (right == T.Zero || (left == T.MinValue && right == -T.One))
        {
            return Option<T>.None;
        }

        return Option<T>.Some(left / right);
    }

    /// <summary>
    /// Adds two integers, saturating at <see cref="IMinMaxValue{TSelf}.MinValue"/> or
    /// <see cref="IMinMaxValue{TSelf}.MaxValue"/> instead of overflowing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T SaturatingAdd<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (right > T.Zero && left > T.MaxValue - right)
        {
            return T.MaxValue;
        }

        if (right < T.Zero && left < T.MinValue - right)
        {
            return T.MinValue;
        }

        return unchecked(left + right);
    }

    /// <summary>
    /// Subtracts <paramref name="right"/> from <paramref name="left"/>, saturating at
    /// <see cref="IMinMaxValue{TSelf}.MinValue"/> or <see cref="IMinMaxValue{TSelf}.MaxValue"/> instead of overflowing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T SaturatingSub<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (right < T.Zero && left > T.MaxValue + right)
        {
            return T.MaxValue;
        }

        if (right > T.Zero && left < T.MinValue + right)
        {
            return T.MinValue;
        }

        return unchecked(left - right);
    }

    /// <summary>
    /// Multiplies two integers, saturating at <see cref="IMinMaxValue{TSelf}.MinValue"/> or
    /// <see cref="IMinMaxValue{TSelf}.MaxValue"/> instead of overflowing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T SaturatingMul<T>(T left, T right)
        where T : IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (CheckedMul(left, right).TryGetValue(out T? result))
        {
            return result;
        }

        bool sameSign = (left >= T.Zero) == (right >= T.Zero);
        return sameSign ? T.MaxValue : T.MinValue;
    }
}
