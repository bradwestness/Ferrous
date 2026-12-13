using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ferrous.Guard;

internal static class NativeLayout
{
    public static nuint ValidatePositiveInt(int value, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0, paramName);
        return checked((nuint)value);
    }

    public static nuint ValidateAlignment(int alignment)
    {
        if (alignment <= 0 || !BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        return checked((nuint)alignment);
    }

    public static bool TryComputeByteLength<T>(int elementCount, out nuint byteLength)
        where T : unmanaged
    {
        if (elementCount < 0)
        {
            byteLength = 0;
            return false;
        }

        // SAFETY: SizeOf<T> is a pure layout query for unmanaged T.
        nuint elemSize = checked((nuint)Unsafe.SizeOf<T>());
        nuint count = (nuint)elementCount;
        if (elemSize > 0 && count > nuint.MaxValue / elemSize)
        {
            byteLength = 0;
            return false;
        }

        byteLength = count * elemSize;
        return true;
    }

    public static nuint AlignOf<T>()
        where T : unmanaged
    {
        AlignProbe<T> probe = new(0, default);

        // SAFETY: Both refs point into the same stack-allocated AlignProbe<T> value; ByteOffset returns the exact CLR alignment offset for Sequential/Explicit structs.
        nint offset = Unsafe.ByteOffset(ref probe.Pad, ref Unsafe.As<T, byte>(ref probe.Value));
        if (offset > 0 && BitOperations.IsPow2(checked((nuint)offset)))
        {
            return checked((nuint)offset);
        }

        // For LayoutKind.Auto structs (including ValueTuple<...>), CoreCLR reorders Value before Pad so offset <= 0;
        // the size delta of an Auto-layout probe equals the exact natural alignment of T.
        // SAFETY: SizeOf is a pure layout query on unmanaged types.
        int autoDiff = Unsafe.SizeOf<AlignProbe<AutoAligned<T>>>() - Unsafe.SizeOf<AutoAligned<T>>();
        return autoDiff > 0 && BitOperations.IsPow2(autoDiff) ? checked((nuint)autoDiff) : 1;
    }

    private struct AlignProbe<T>(byte pad, T value)
        where T : unmanaged
    {
        public byte Pad = pad;
        public T Value = value;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct AutoAligned<T>
        where T : unmanaged
    {
        public T Value;
    }
}
