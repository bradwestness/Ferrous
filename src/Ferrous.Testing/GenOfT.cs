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
