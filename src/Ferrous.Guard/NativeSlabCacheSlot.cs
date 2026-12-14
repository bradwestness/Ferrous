using System.Numerics;

namespace Ferrous.Guard;

/// <summary>
/// Per-slot metadata and ABA-safe pin-identity tracking for <see cref="NativeSlabCache{TKey}"/>.
/// </summary>
internal struct NativeSlabCacheSlot<TKey>
    where TKey : notnull
{
    public const int StateEmpty = 0;
    public const int StateResident = 1;
    public const int StateDetached = 2;

    public TKey Key;
    public int HashCode;
    public int PayloadLength;
    public int State;
    public int PinCount;
    public ulong Generation;
    public ulong IssuedPinMask;
    public ulong ActivePinMask;
    public HashSet<ulong>? OverflowTokens;
    public bool Referenced;

    public readonly bool IsPinValid(ulong generation, ulong pinMask, ulong overflowToken)
    {
        if (Generation != generation || PinCount <= 0)
        {
            return false;
        }

        return pinMask != 0
            ? (ActivePinMask & pinMask) != 0
            : overflowToken != 0 && OverflowTokens is { } tokens && tokens.Contains(overflowToken);
    }

    public (ulong PinMask, ulong OverflowToken) AcquirePinIdentity(ref ulong nextOverflowToken)
    {
        if (IssuedPinMask != ulong.MaxValue)
        {
            int bit = BitOperations.TrailingZeroCount(~IssuedPinMask);
            ulong mask = 1UL << bit;
            IssuedPinMask |= mask;
            ActivePinMask |= mask;
            return (mask, 0);
        }

        ulong token = checked(++nextOverflowToken);
        OverflowTokens ??= [];
        OverflowTokens.Add(token);
        return (0, token);
    }

    public bool TryConsumePin(ulong generation, ulong pinMask, ulong overflowToken)
    {
        if (Generation != generation || PinCount <= 0)
        {
            return false;
        }

        if (pinMask != 0)
        {
            if ((ActivePinMask & pinMask) == 0)
            {
                return false;
            }

            ActivePinMask &= ~pinMask;
        }
        else if (overflowToken == 0 || OverflowTokens is null || !OverflowTokens.Remove(overflowToken))
        {
            return false;
        }

        PinCount--;
        return true;
    }

    public void ResetPinEpoch()
    {
        // Bump generation and reset issued mask whenever the pin epoch drains to zero,
        // ensuring no stale pin copy from an earlier epoch can ever collide with future pins.
        Generation = checked(Generation + 1);
        IssuedPinMask = 0;
        ActivePinMask = 0;
        OverflowTokens?.Clear();
    }

    public void PopulateResident(TKey key, int hash, int payloadLength)
    {
        Key = key;
        HashCode = hash;
        PayloadLength = payloadLength;
        State = StateResident;
        Referenced = true;
        PinCount = 0;
        IssuedPinMask = 0;
        ActivePinMask = 0;
        OverflowTokens?.Clear();
    }

    public void ResetToEmptyWithNextGeneration()
    {
        ulong nextGen = checked(Generation + 1);
        this = new NativeSlabCacheSlot<TKey> { Generation = nextGen, State = StateEmpty };
    }
}
