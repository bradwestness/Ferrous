using System.Diagnostics.CodeAnalysis;
using Ferrous.Results;

namespace Ferrous.Testing;

/// <summary>
/// A composable, deterministic value generator with optional shrinking for property-based testing
/// with <see cref="PropAssert"/> (inspired by Rust's <c>proptest</c>).
/// </summary>
/// <typeparam name="T">The generated value type.</typeparam>
public sealed class Gen<T>
{
    private readonly Func<Random, T> _sample;
    private readonly Func<T, IEnumerable<T>> _shrink;

    /// <summary>
    /// Initializes a new <see cref="Gen{T}"/> with a sampling function and optional shrinker.
    /// </summary>
    public Gen(Func<Random, T> sample, Func<T, IEnumerable<T>>? shrink = null)
    {
        _sample = sample ?? throw new ArgumentNullException(nameof(sample));
        _shrink = shrink ?? (static _ => []);
    }

    /// <summary>Generates a single value using the supplied pseudo-random generator.</summary>
    public T Sample(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        return _sample(random);
    }

    /// <summary>Yields simpler candidate values derived from <paramref name="value"/> for counterexample shrinking.</summary>
    public IEnumerable<T> Shrink(T value) => _shrink(value);

    /// <summary>Projects generated values into <typeparamref name="TResult"/>.</summary>
    public Gen<TResult> Select<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new Gen<TResult>(rng => selector(_sample(rng)));
    }

    /// <summary>Filters generated and shrunk values to those satisfying <paramref name="predicate"/>.</summary>
    public Gen<T> Where(Func<T, bool> predicate, int maxAttempts = 100)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAttempts, 0);

        return new Gen<T>(
            rng =>
            {
                for (int i = 0; i < maxAttempts; i++)
                {
                    T candidate = _sample(rng);
                    if (predicate(candidate))
                    {
                        return candidate;
                    }
                }

                throw new FerrousAssertionException(
                    $"Gen<{typeof(T).Name}>.Where could not produce a matching value after {maxAttempts} attempts.");
            },
            value => _shrink(value).Where(predicate));
    }
}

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
                return (int)(min + (rng.NextInt64(0, range)));
            },
            value => ShrinkInt(value, min, max));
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
            value => ShrinkLong(value, min, max));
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
            value => ShrinkDouble(value, min, max));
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
            value => ShrinkDecimal(value, min, max));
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
            value => ShrinkString(value, minLength));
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
            value => ShrinkString(value.Value, minLength: 1)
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
            value => ShrinkOption(value, inner));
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
            value => ShrinkResult(value, okGen, errGen));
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
            value => ShrinkList(value, elementGen, minCount));
    }

    private static IEnumerable<int> ShrinkInt(int value, int min, int max)
    {
        int target = min <= 0 && max >= 0 ? 0 : (Math.Abs((long)min) <= Math.Abs((long)max) ? min : max);
        if (value == target)
        {
            yield break;
        }

        yield return target;
        int current = value;
        while (current != target)
        {
            int next = target + ((current - target) / 2);
            if (next == current)
            {
                break;
            }

            if (next != target)
            {
                yield return next;
            }

            current = next;
        }

        int step = value > target ? value - 1 : value + 1;
        if (step != target && step >= min && step <= max)
        {
            yield return step;
        }
    }

    private static IEnumerable<long> ShrinkLong(long value, long min, long max)
    {
        long target = min <= 0 && max >= 0 ? 0 : min;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        long half = target + ((value - target) / 2);
        if (half != value && half != target)
        {
            yield return half;
        }
    }

    private static IEnumerable<double> ShrinkDouble(double value, double min, double max)
    {
        double target = min <= 0.0 && max >= 0.0 ? 0.0 : min;
        if (Math.Abs(value - target) < 1e-9)
        {
            yield break;
        }

        yield return target;
        yield return target + ((value - target) / 2.0);
    }

    private static IEnumerable<decimal> ShrinkDecimal(decimal value, decimal min, decimal max)
    {
        decimal target = min <= 0m && max >= 0m ? 0m : min;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        decimal half = Math.Round(target + ((value - target) / 2m), 2);
        if (half != value && half != target)
        {
            yield return half;
        }
    }

    private static IEnumerable<string> ShrinkString(string value, int minLength)
    {
        if (value.Length <= minLength)
        {
            yield break;
        }

        if (minLength == 0)
        {
            yield return string.Empty;
        }

        int half = Math.Max(minLength, value.Length / 2);
        if (half < value.Length)
        {
            yield return value[..half];
            yield return value[^half..];
        }

        for (int i = 0; i < value.Length; i++)
        {
            yield return value.Remove(i, 1);
        }
    }

    private static IEnumerable<Option<T>> ShrinkOption<T>(Option<T> value, Gen<T> inner)
    {
        if (value.IsNone)
        {
            yield break;
        }

        yield return Ferrous.Results.Option.None<T>();
        foreach (T shrunk in inner.Shrink(value.Unwrap()))
        {
            yield return Ferrous.Results.Option.Some(shrunk);
        }
    }

    private static IEnumerable<Result<T, TError>> ShrinkResult<T, TError>(
        Result<T, TError> value,
        Gen<T> okGen,
        Gen<TError> errGen)
    {
        if (value.IsOk)
        {
            foreach (T shrunk in okGen.Shrink(value.Unwrap()))
            {
                yield return Ferrous.Results.Result.Ok<T, TError>(shrunk);
            }
        }
        else if (value.IsErr)
        {
            foreach (TError shrunk in errGen.Shrink(value.UnwrapErr()))
            {
                yield return Ferrous.Results.Result.Err<T, TError>(shrunk);
            }
        }
    }

    private static IEnumerable<List<T>> ShrinkList<T>(List<T> value, Gen<T> elementGen, int minCount)
    {
        if (value.Count > minCount)
        {
            if (minCount == 0)
            {
                yield return [];
            }

            int half = Math.Max(minCount, value.Count / 2);
            if (half < value.Count)
            {
                yield return value.GetRange(0, half);
                yield return value.GetRange(value.Count - half, half);
            }

            for (int i = 0; i < value.Count; i++)
            {
                var copy = new List<T>(value);
                copy.RemoveAt(i);
                yield return copy;
            }
        }

        for (int i = 0; i < value.Count; i++)
        {
            foreach (T shrunkElem in elementGen.Shrink(value[i]))
            {
                var copy = new List<T>(value) { [i] = shrunkElem };
                yield return copy;
            }
        }
    }
}
