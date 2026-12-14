using System.Diagnostics.CodeAnalysis;
using Ferrous.Results;

namespace Ferrous.Testing;

/// <summary>
/// Built-in <see cref="Gen{T}"/> factories for primitives, collections, and Ferrous types
/// (<see cref="NonEmptyString"/>, <see cref="NonZero{T}"/>, <see cref="Option{T}"/>, <see cref="Result{T, TError}"/>).
/// </summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Idiomatic generator factory names matching primitive types.")]
public static class Gen
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 _-";

    /// <summary>Generates integers in the inclusive range [<paramref name="min"/>, <paramref name="max"/>], shrinking toward 0.</summary>
    public static Gen<int> Int(int min = -10_000, int max = 10_000)
    {
        if (min > max)
        {
            throw new ArgumentOutOfRangeException(nameof(min), "min must be <= max.");
        }

        return new Gen<int>(
            rng =>
            {
                long range = (long)max - min + 1L;
                return (int)(min + rng.NextInt64(0, range));
            },
            value => GenShrinkers.ShrinkInt(value, min, max));
    }

    /// <summary>Generates 64-bit integers in [<paramref name="min"/>, <paramref name="max"/>], shrinking toward 0.</summary>
    public static Gen<long> Long(long min = -1_000_000, long max = 1_000_000)
    {
        if (min > max)
        {
            throw new ArgumentOutOfRangeException(nameof(min), "min must be <= max.");
        }

        return new Gen<long>(
            rng => max == long.MaxValue ? rng.NextInt64(min, max) : rng.NextInt64(min, max + 1),
            value => GenShrinkers.ShrinkLong(value, min, max));
    }

    /// <summary>Generates booleans, shrinking <see langword="true"/> to <see langword="false"/>.</summary>
    public static Gen<bool> Bool()
    {
        return new Gen<bool>(
            rng => rng.Next(2) == 1,
            static value => value ? [false] : []);
    }

    /// <summary>Generates finite <see cref="double"/> values in [<paramref name="min"/>, <paramref name="max"/>].</summary>
    public static Gen<double> Double(double min = -1000.0, double max = 1000.0)
    {
        if (min > max)
        {
            throw new ArgumentOutOfRangeException(nameof(min), "min must be <= max.");
        }

        return new Gen<double>(
            rng => min + (rng.NextDouble() * (max - min)),
            value => GenShrinkers.ShrinkDouble(value, min, max));
    }

    /// <summary>Generates <see cref="decimal"/> values in [<paramref name="min"/>, <paramref name="max"/>], shrinking toward 0.</summary>
    public static Gen<decimal> Decimal(decimal min = -1000m, decimal max = 1000m)
    {
        if (min > max)
        {
            throw new ArgumentOutOfRangeException(nameof(min), "min must be <= max.");
        }

        return new Gen<decimal>(
            rng => Math.Round(min + ((decimal)rng.NextDouble() * (max - min)), 2),
            value => GenShrinkers.ShrinkDecimal(value, min, max));
    }

    /// <summary>Generates deterministic <see cref="System.Guid"/> values from the RNG stream.</summary>
    public static Gen<Guid> Guid()
    {
        return new Gen<Guid>(rng =>
        {
            byte[] bytes = new byte[16];
            rng.NextBytes(bytes);
            return new Guid(bytes);
        });
    }

    /// <summary>Generates UTC <see cref="System.DateTimeOffset"/> values between <paramref name="minYear"/> and <paramref name="maxYear"/>.</summary>
    public static Gen<DateTimeOffset> DateTimeOffset(int minYear = 2000, int maxYear = 2035)
    {
        if (minYear > maxYear)
        {
            throw new ArgumentOutOfRangeException(nameof(minYear), "minYear must be <= maxYear.");
        }

        long minTicks = new DateTimeOffset(minYear, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
        long maxTicks = new DateTimeOffset(maxYear, 12, 31, 23, 59, 59, TimeSpan.Zero).Ticks;
        return new Gen<DateTimeOffset>(
            rng => new DateTimeOffset(rng.NextInt64(minTicks, maxTicks), TimeSpan.Zero),
            value => value.Ticks == minTicks ? [] : [new DateTimeOffset(minTicks, TimeSpan.Zero)]);
    }

    /// <summary>
    /// Wraps an underlying <see cref="Gen{T}"/> into a strongly-typed <c>[Newtype]</c> generator while preserving shrinking.
    /// </summary>
    public static Gen<TNewtype> Newtype<TNewtype, TUnderlying>(
        Gen<TUnderlying> underlyingGen,
        Func<TUnderlying, TNewtype> wrap,
        Func<TNewtype, TUnderlying> unwrap)
    {
        ArgumentNullException.ThrowIfNull(underlyingGen);
        ArgumentNullException.ThrowIfNull(wrap);
        ArgumentNullException.ThrowIfNull(unwrap);

        return new Gen<TNewtype>(
            rng => wrap(underlyingGen.Sample(rng)),
            value => underlyingGen.Shrink(unwrap(value)).Select(wrap));
    }

    /// <summary>
    /// Composes multiple generators (ideal for <c>[DiscriminatedUnion]</c> variants), selecting one uniformly
    /// per sample and preserving shrinking within the chosen variant.
    /// </summary>
    public static Gen<T> OneOfGen<T>(params Gen<T>[] generators)
    {
        ArgumentNullException.ThrowIfNull(generators);
        if (generators.Length == 0)
        {
            throw new ArgumentException("At least one generator must be provided.", nameof(generators));
        }

        Gen<T>[] copy = (Gen<T>[])generators.Clone();
        return new Gen<T>(
            rng => copy[rng.Next(copy.Length)].Sample(rng),
            value => copy.SelectMany(g => g.Shrink(value)));
    }

    /// <summary>Generates ASCII strings of length [<paramref name="minLength"/>, <paramref name="maxLength"/>], shrinking toward shorter strings.</summary>
    public static Gen<string> String(int minLength = 0, int maxLength = 32)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minLength);
        if (minLength > maxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(minLength), "minLength must be <= maxLength.");
        }

        return new Gen<string>(
            rng =>
            {
                int len = rng.Next(minLength, maxLength + 1);
                char[] chars = new char[len];
                for (int i = 0; i < len; i++)
                {
                    chars[i] = Alphabet[rng.Next(Alphabet.Length)];
                }

                return new string(chars);
            },
            value => GenShrinkers.ShrinkString(value, minLength));
    }

    /// <summary>Generates guaranteed valid <see cref="Ferrous.Results.NonEmptyString"/> values.</summary>
    public static Gen<NonEmptyString> NonEmptyString(int maxLength = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);

        return new Gen<NonEmptyString>(
            rng =>
            {
                int len = rng.Next(1, maxLength + 1);
                char[] chars = new char[len];
                // Ensure at least the first character is non-whitespace.
                chars[0] = Alphabet[rng.Next(Alphabet.Length - 3)];
                for (int i = 1; i < len; i++)
                {
                    chars[i] = Alphabet[rng.Next(Alphabet.Length)];
                }

                return Ferrous.Results.NonEmptyString.TryCreate(new string(chars)).Unwrap();
            },
            value => GenShrinkers.ShrinkString(value.Value, minLength: 1)
                .Select(Ferrous.Results.NonEmptyString.TryCreate)
                .Where(static opt => opt.IsSome)
                .Select(static opt => opt.Unwrap()));
    }

    /// <summary>Generates guaranteed valid <see cref="NonZero{T}"/> integers.</summary>
    public static Gen<NonZero<int>> NonZeroInt(int min = -1000, int max = 1000)
    {
        if (min > max || (min == 0 && max == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(min), "Range must contain at least one non-zero integer.");
        }

        Gen<int> intGen = Int(min, max).Where(static x => x != 0);
        return new Gen<NonZero<int>>(
            rng => NonZero<int>.TryCreate(intGen.Sample(rng)).Unwrap(),
            value => intGen.Shrink(value.Value).Select(static x => NonZero<int>.TryCreate(x).Unwrap()));
    }

    /// <summary>Generates <see cref="Option{T}"/> values, shrinking <c>Some(x)</c> toward <c>None</c> and simpler <c>Some</c> values.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Matches Ferrous Option<T> type name.")]
    public static Gen<Option<T>> Option<T>(Gen<T> inner, double noneProbability = 0.2)
    {
        ArgumentNullException.ThrowIfNull(inner);

        return new Gen<Option<T>>(
            rng => rng.NextDouble() < noneProbability
                ? Ferrous.Results.Option.None<T>()
                : Ferrous.Results.Option.Some(inner.Sample(rng)),
            value => GenShrinkers.ShrinkOption(value, inner));
    }

    /// <summary>Generates <see cref="Result{T, TError}"/> values, shrinking both <c>Ok</c> and <c>Err</c> payloads.</summary>
    public static Gen<Result<T, TError>> Result<T, TError>(
        Gen<T> okGen,
        Gen<TError> errGen,
        double errProbability = 0.3)
    {
        ArgumentNullException.ThrowIfNull(okGen);
        ArgumentNullException.ThrowIfNull(errGen);

        return new Gen<Result<T, TError>>(
            rng => rng.NextDouble() < errProbability
                ? Ferrous.Results.Result.Err<T, TError>(errGen.Sample(rng))
                : Ferrous.Results.Result.Ok<T, TError>(okGen.Sample(rng)),
            value => GenShrinkers.ShrinkResult(value, okGen, errGen));
    }

    /// <summary>Picks uniformly from <paramref name="choices"/>, shrinking toward the first choice.</summary>
    public static Gen<T> OneOf<T>(params T[] choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (choices.Length == 0)
        {
            throw new ArgumentException("At least one choice must be provided.", nameof(choices));
        }

        T[] copy = (T[])choices.Clone();
        return new Gen<T>(
            rng => copy[rng.Next(copy.Length)],
            value => EqualityComparer<T>.Default.Equals(value, copy[0]) ? [] : [copy[0]]);
    }

    /// <summary>Generates lists of length [<paramref name="minCount"/>, <paramref name="maxCount"/>], shrinking length and elements.</summary>
    public static Gen<List<T>> List<T>(Gen<T> elementGen, int minCount = 0, int maxCount = 16)
    {
        ArgumentNullException.ThrowIfNull(elementGen);
        ArgumentOutOfRangeException.ThrowIfNegative(minCount);
        if (minCount > maxCount)
        {
            throw new ArgumentOutOfRangeException(nameof(minCount), "minCount must be <= maxCount.");
        }

        return new Gen<List<T>>(
            rng =>
            {
                int count = rng.Next(minCount, maxCount + 1);
                var list = new List<T>(count);
                for (int i = 0; i < count; i++)
                {
                    list.Add(elementGen.Sample(rng));
                }

                return list;
            },
            value => GenShrinkers.ShrinkList(value, elementGen, minCount));
    }
}
