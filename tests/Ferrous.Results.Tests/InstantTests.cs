using Xunit;

namespace Ferrous.Results.Tests;

public sealed class InstantTests
{
    private sealed class ManualTimeProvider(long initialTimestamp = 0) : TimeProvider
    {
        private long _timestamp = initialTimestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan delta) => _timestamp += delta.Ticks;
    }

    [Fact]
    public void Now_SystemStopwatch_MeasuresMonotonicElapsed()
    {
        Instant start = Instant.Now();
        Instant end = Instant.Now();

        Assert.True(start.Timestamp > 0);
        Assert.True(end >= start);
        Assert.True(start.Elapsed() >= TimeSpan.Zero);
        Assert.True(end.DurationSince(start) >= TimeSpan.Zero);
        Assert.True(end - start >= TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, start.SaturatingDurationSince(end));
        Assert.True(end.CheckedDurationSince(start).IsSome);
    }

    [Fact]
    public void Now_WithTimeProvider_IsDeterministicIncludingZeroTimestamp()
    {
        var clock = new ManualTimeProvider(initialTimestamp: 0);
        Instant t0 = Instant.Now(clock);
        Assert.Equal(0L, t0.Timestamp);
        Assert.Equal("Instant(0)", t0.ToString());

        clock.Advance(TimeSpan.FromMilliseconds(250));
        Instant t1 = Instant.Now(clock);

        Assert.Equal(TimeSpan.FromMilliseconds(250), t0.Elapsed());
        Assert.Equal(TimeSpan.FromMilliseconds(250), t1.DurationSince(t0));
        Assert.Equal(TimeSpan.FromMilliseconds(250), t1 - t0);
        Assert.Equal(TimeSpan.FromMilliseconds(250), t1.SaturatingDurationSince(t0));
        Assert.Equal(Option<TimeSpan>.Some(TimeSpan.FromMilliseconds(250)), t1.CheckedDurationSince(t0));

        // Reversed ordering
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = t0.DurationSince(t1));
        Assert.Equal(TimeSpan.Zero, t0.SaturatingDurationSince(t1));
        Assert.Equal(Option<TimeSpan>.None, t0.CheckedDurationSince(t1));

        // Comparisons & equality
        Assert.True(t0 < t1);
        Assert.True(t0 <= t1);
        Assert.True(t1 > t0);
        Assert.True(t1 >= t0);
        Assert.True(t0 != t1);
        Assert.False(t0 == t1);
        Assert.True(t0.Equals((object)t0));
        Assert.False(t0.Equals("not-an-instant"));
        Assert.Equal(t0.GetHashCode(), t0.GetHashCode());
        Assert.True(t0.CompareTo(t1) < 0);
    }

    [Fact]
    public void MismatchedTimeProviders_ThrowInvalidOperationException()
    {
        var clockA = new ManualTimeProvider(100);
        var clockB = new ManualTimeProvider(200);

        Instant a = Instant.Now(clockA);
        Instant b = Instant.Now(clockB);
        Instant sys = Instant.Now();

        Assert.False(a.Equals(b));
        Assert.Throws<InvalidOperationException>(() => _ = b.DurationSince(a));
        Assert.Throws<InvalidOperationException>(() => _ = b.SaturatingDurationSince(a));
        Assert.Throws<InvalidOperationException>(() => _ = b.CheckedDurationSince(a));
        Assert.Throws<InvalidOperationException>(() => _ = a.CompareTo(b));
        Assert.Throws<InvalidOperationException>(() => _ = a.CompareTo(sys));
    }

    [Fact]
    public void DefaultInstant_AndNullProvider_Throw()
    {
        Instant uninit = default;
        Instant valid = Instant.Now();

        Assert.Equal("Instant(uninitialized)", uninit.ToString());
        Assert.Throws<InvalidOperationException>(() => _ = uninit.Timestamp);
        Assert.Throws<InvalidOperationException>(() => _ = uninit.Elapsed());
        Assert.Throws<InvalidOperationException>(() => _ = uninit.DurationSince(valid));
        Assert.Throws<InvalidOperationException>(() => _ = valid.DurationSince(uninit));
        Assert.Throws<InvalidOperationException>(() => _ = uninit.CompareTo(valid));
        Assert.Throws<ArgumentNullException>(() => _ = Instant.Now(null!));
    }

    [Fact]
    public void Instant_OperationsAreZeroAllocation()
    {
        var clock = new ManualTimeProvider(10);

        // Warm up JIT
        _ = Run(clock);

        long before = GC.GetAllocatedBytesForCurrentThread();
        TimeSpan elapsed = Run(clock);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(TimeSpan.FromMilliseconds(5), elapsed);
        Assert.Equal(0, after - before);

        static TimeSpan Run(ManualTimeProvider provider)
        {
            Instant a = Instant.Now(provider);
            provider.Advance(TimeSpan.FromMilliseconds(5));
            Instant b = Instant.Now(provider);
            return b.DurationSince(a);
        }
    }
}
