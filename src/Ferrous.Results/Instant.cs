using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Ferrous.Results;

/// <summary>
/// A zero-allocation monotonic clock measurement (Rust's <c>std::time::Instant</c>) backed by
/// <see cref="Stopwatch.GetTimestamp()"/> or an injected <see cref="TimeProvider"/>.
/// Immune to wall-clock adjustments (NTP/DST) and safe for measuring elapsed durations.
/// </summary>
[NoDefault]
public readonly struct Instant : IEquatable<Instant>, IComparable<Instant>
{
    private readonly long _timestamp;
    private readonly TimeProvider? _timeProvider;
    private readonly bool _isInitialized;

    private Instant(long timestamp, TimeProvider? timeProvider)
    {
        _timestamp = timestamp;
        _timeProvider = timeProvider;
        _isInitialized = true;
    }

    /// <summary>Gets the raw monotonic timestamp captured when this <see cref="Instant"/> was created.</summary>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    public long Timestamp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            EnsureInitialized();
            return _timestamp;
        }
    }

    /// <summary>Captures the current monotonic timestamp using <see cref="Stopwatch.GetTimestamp()"/>.</summary>
    /// <returns>An initialized <see cref="Instant"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Instant Now() => new(Stopwatch.GetTimestamp(), timeProvider: null);

    /// <summary>Captures the current monotonic timestamp using <paramref name="timeProvider"/>.</summary>
    /// <param name="timeProvider">The <see cref="TimeProvider"/> to read timestamps and elapsed time from.</param>
    /// <returns>An initialized <see cref="Instant"/> bound to <paramref name="timeProvider"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Instant Now(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return new Instant(timeProvider.GetTimestamp(), timeProvider);
    }

    /// <summary>Returns the amount of time elapsed since this <see cref="Instant"/> was captured.</summary>
    /// <returns>The elapsed <see cref="TimeSpan"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if default-initialized.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TimeSpan Elapsed()
    {
        EnsureInitialized();
        return _timeProvider is not null
            ? _timeProvider.GetElapsedTime(_timestamp)
            : Stopwatch.GetElapsedTime(_timestamp);
    }

    /// <summary>
    /// Returns the amount of time elapsed from <paramref name="earlier"/> to this <see cref="Instant"/>.
    /// </summary>
    /// <param name="earlier">An earlier <see cref="Instant"/> from the same clock source.</param>
    /// <returns>The non-negative elapsed <see cref="TimeSpan"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if either instant is default-initialized or uses a different <see cref="TimeProvider"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="earlier"/> is later than this <see cref="Instant"/>.</exception>
    public TimeSpan DurationSince(Instant earlier)
    {
        ValidateCompatible(earlier);
        if (_timestamp < earlier._timestamp)
        {
            throw new ArgumentOutOfRangeException(nameof(earlier), "The earlier instant must not be later than this instant.");
        }

        return ComputeElapsed(earlier._timestamp, _timestamp);
    }

    /// <summary>
    /// Returns the amount of time elapsed from <paramref name="earlier"/> to this <see cref="Instant"/>,
    /// or <see cref="TimeSpan.Zero"/> if <paramref name="earlier"/> is later than this <see cref="Instant"/>.
    /// </summary>
    /// <param name="earlier">Another <see cref="Instant"/> from the same clock source.</param>
    /// <returns>The elapsed <see cref="TimeSpan"/>, or <see cref="TimeSpan.Zero"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if either instant is default-initialized or uses a different <see cref="TimeProvider"/>.</exception>
    public TimeSpan SaturatingDurationSince(Instant earlier)
    {
        ValidateCompatible(earlier);
        return _timestamp <= earlier._timestamp
            ? TimeSpan.Zero
            : ComputeElapsed(earlier._timestamp, _timestamp);
    }

    /// <summary>
    /// Returns <see cref="Option{T}.Some"/> with the elapsed duration from <paramref name="earlier"/> to this
    /// <see cref="Instant"/>, or <see cref="Option{T}.None"/> if <paramref name="earlier"/> is later.
    /// </summary>
    /// <param name="earlier">Another <see cref="Instant"/> from the same clock source.</param>
    /// <returns><see cref="Option{T}.Some"/> when <paramref name="earlier"/> is not later; otherwise <see cref="Option{T}.None"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if either instant is default-initialized or uses a different <see cref="TimeProvider"/>.</exception>
    public Option<TimeSpan> CheckedDurationSince(Instant earlier)
    {
        ValidateCompatible(earlier);
        return _timestamp < earlier._timestamp
            ? Option<TimeSpan>.None
            : Option<TimeSpan>.Some(ComputeElapsed(earlier._timestamp, _timestamp));
    }

    /// <inheritdoc />
    public bool Equals(Instant other)
    {
        return _isInitialized == other._isInitialized
            && _timestamp == other._timestamp
            && ReferenceEquals(_timeProvider, other._timeProvider);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Instant other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_isInitialized, _timestamp, _timeProvider);

    /// <inheritdoc />
    public int CompareTo(Instant other)
    {
        ValidateCompatible(other);
        return _timestamp.CompareTo(other._timestamp);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return _isInitialized
            ? string.Create(CultureInfo.InvariantCulture, $"Instant({_timestamp})")
            : "Instant(uninitialized)";
    }

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Instant left, Instant right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Instant left, Instant right) => !left.Equals(right);

    /// <summary>Less-than operator.</summary>
    public static bool operator <(Instant left, Instant right) => left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal operator.</summary>
    public static bool operator <=(Instant left, Instant right) => left.CompareTo(right) <= 0;

    /// <summary>Greater-than operator.</summary>
    public static bool operator >(Instant left, Instant right) => left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal operator.</summary>
    public static bool operator >=(Instant left, Instant right) => left.CompareTo(right) >= 0;

    /// <summary>Computes the elapsed duration from <paramref name="earlier"/> to <paramref name="later"/>.</summary>
    public static TimeSpan operator -(Instant later, Instant earlier) => later.DurationSince(earlier);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureInitialized()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException("Cannot use a default-initialized Instant. Create one via Instant.Now().");
        }
    }

    private void ValidateCompatible(Instant other)
    {
        EnsureInitialized();
        other.EnsureInitialized();
        if (!ReferenceEquals(_timeProvider, other._timeProvider))
        {
            throw new InvalidOperationException("Cannot compare or subtract Instants created from different TimeProvider sources.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TimeSpan ComputeElapsed(long startTimestamp, long endTimestamp)
    {
        return _timeProvider is not null
            ? _timeProvider.GetElapsedTime(startTimestamp, endTimestamp)
            : Stopwatch.GetElapsedTime(startTimestamp, endTimestamp);
    }
}
