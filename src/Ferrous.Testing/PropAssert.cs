using System.Collections;
using System.Globalization;

namespace Ferrous.Testing;

/// <summary>
/// Framework-agnostic property-based testing assertions with deterministic seeds and automatic
/// counterexample shrinking (inspired by Rust's <c>proptest</c>).
/// </summary>
public static class PropAssert
{
    /// <summary>
    /// Verifies that <paramref name="property"/> holds (does not throw) for <paramref name="iterations"/>
    /// generated inputs from <paramref name="generator"/>. On failure, shrinks the counterexample and
    /// throws <see cref="FerrousAssertionException"/> with the deterministic replay seed.
    /// </summary>
    public static void ForAll<T>(
        Gen<T> generator,
        Action<T> property,
        int iterations = 100,
        int? seed = null,
        int maxShrinkSteps = 200)
    {
        ArgumentNullException.ThrowIfNull(generator);
        ArgumentNullException.ThrowIfNull(property);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(iterations, 0);

        int resolvedSeed = seed ?? Random.Shared.Next();
        var rng = new Random(resolvedSeed);

        for (int i = 0; i < iterations; i++)
        {
            T input = generator.Sample(rng);
            Exception? failure = TryRun(input, property);
            if (failure is null)
            {
                continue;
            }

            (T minimal, Exception minimalFailure, int shrinks) = ShrinkFailure(
                generator,
                input,
                failure,
                property,
                maxShrinkSteps);

            throw BuildFailureException(i + 1, resolvedSeed, input, minimal, shrinks, minimalFailure);
        }
    }

    /// <summary>
    /// Verifies that <paramref name="predicate"/> returns <see langword="true"/> for <paramref name="iterations"/>
    /// generated inputs from <paramref name="generator"/>.
    /// </summary>
    public static void ForAll<T>(
        Gen<T> generator,
        Func<T, bool> predicate,
        int iterations = 100,
        int? seed = null,
        int maxShrinkSteps = 200)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ForAll(
            generator,
            value =>
            {
                if (!predicate(value))
                {
                    throw new FerrousAssertionException("Property predicate returned false.");
                }
            },
            iterations,
            seed,
            maxShrinkSteps);
    }

    /// <summary>
    /// Verifies a two-input property across <paramref name="gen1"/> and <paramref name="gen2"/>,
    /// shrinking both arguments independently on failure.
    /// </summary>
    public static void ForAll<T1, T2>(
        Gen<T1> gen1,
        Gen<T2> gen2,
        Action<T1, T2> property,
        int iterations = 100,
        int? seed = null,
        int maxShrinkSteps = 200)
    {
        ArgumentNullException.ThrowIfNull(gen1);
        ArgumentNullException.ThrowIfNull(gen2);
        ArgumentNullException.ThrowIfNull(property);

        var pairGen = new Gen<(T1 First, T2 Second)>(
            rng => (gen1.Sample(rng), gen2.Sample(rng)),
            pair => ShrinkPair(pair, gen1, gen2));

        ForAll(pairGen, pair => property(pair.First, pair.Second), iterations, seed, maxShrinkSteps);
    }

    /// <summary>
    /// Verifies a two-input boolean predicate across <paramref name="gen1"/> and <paramref name="gen2"/>.
    /// </summary>
    public static void ForAll<T1, T2>(
        Gen<T1> gen1,
        Gen<T2> gen2,
        Func<T1, T2, bool> predicate,
        int iterations = 100,
        int? seed = null,
        int maxShrinkSteps = 200)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ForAll(
            gen1,
            gen2,
            (a, b) =>
            {
                if (!predicate(a, b))
                {
                    throw new FerrousAssertionException("Property predicate returned false.");
                }
            },
            iterations,
            seed,
            maxShrinkSteps);
    }

    private static Exception? TryRun<T>(T value, Action<T> property)
    {
        try
        {
            property(value);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static (T Minimal, Exception Failure, int Shrinks) ShrinkFailure<T>(
        Gen<T> generator,
        T initial,
        Exception initialFailure,
        Action<T> property,
        int maxShrinkSteps)
    {
        T current = initial;
        Exception currentFailure = initialFailure;
        int shrinks = 0;

        while (shrinks < maxShrinkSteps)
        {
            bool improved = false;
            foreach (T candidate in generator.Shrink(current))
            {
                Exception? candidateFailure = TryRun(candidate, property);
                if (candidateFailure is not null)
                {
                    current = candidate;
                    currentFailure = candidateFailure;
                    shrinks++;
                    improved = true;
                    break;
                }
            }

            if (!improved)
            {
                break;
            }
        }

        return (current, currentFailure, shrinks);
    }

    private static IEnumerable<(T1, T2)> ShrinkPair<T1, T2>((T1 First, T2 Second) pair, Gen<T1> gen1, Gen<T2> gen2)
    {
        foreach (T1 s1 in gen1.Shrink(pair.First))
        {
            yield return (s1, pair.Second);
        }

        foreach (T2 s2 in gen2.Shrink(pair.Second))
        {
            yield return (pair.First, s2);
        }
    }

    private static FerrousAssertionException BuildFailureException<T>(
        int iteration,
        int seed,
        T original,
        T minimal,
        int shrinks,
        Exception failure)
    {
        string minimalText = FormatValue(minimal);
        string shrinkNote = shrinks > 0
            ? $" (shrunk {shrinks} time(s) from {FormatValue(original)})"
            : string.Empty;

        string message = string.Format(
            CultureInfo.InvariantCulture,
            "Property failed on iteration {0} (seed: {1}) with counterexample: {2}{3}. Failure: {4}",
            iteration,
            seed,
            minimalText,
            shrinkNote,
            failure.Message);

        return new FerrousAssertionException(message, failure);
    }

    private static string FormatValue<T>(T value)
    {
        if (value is null)
        {
            return "<null>";
        }

        if (value is string s)
        {
            return $"\"{s}\"";
        }

        if (value is IEnumerable enumerable)
        {
            var parts = new List<string>();
            foreach (object? item in enumerable)
            {
                parts.Add(item?.ToString() ?? "<null>");
            }

            return $"[{string.Join(", ", parts)}]";
        }

        return value.ToString() ?? "<null>";
    }
}
