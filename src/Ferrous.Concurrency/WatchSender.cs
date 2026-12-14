namespace Ferrous.Concurrency;

/// <summary>
/// The producer side of a <see cref="WatchChannel"/> that publishes latest-value updates to any number
/// of <see cref="WatchReceiver{T}"/> subscribers.
/// </summary>
/// <typeparam name="T">The broadcast value type.</typeparam>
public sealed class WatchSender<T> : IDisposable
{
    private readonly WatchState<T> _state;

    internal WatchSender(WatchState<T> state)
    {
        _state = state;
    }

    /// <summary>Gets the most recently published value.</summary>
    public T Current => _state.ReadCurrent();

    /// <summary>Gets the monotonic update version (0 initially, incremented on each publish).</summary>
    public ulong Version => _state.ReadVersion();

    /// <summary>Gets a value indicating whether this sender has been disposed (closing the channel).</summary>
    public bool IsClosed => _state.IsClosed;

    /// <summary>
    /// Publishes <paramref name="value"/> as the latest snapshot and wakes all waiting receivers.
    /// Intermediate values between awaits are coalesced so slow readers always observe the newest state.
    /// </summary>
    /// <param name="value">The new value to publish.</param>
    /// <exception cref="ObjectDisposedException">Thrown if this sender has been disposed.</exception>
    public void Send(T value)
    {
        _state.Send(value);
    }

    /// <summary>
    /// Atomically transforms the current value via <paramref name="updater"/>, publishes the result,
    /// and wakes all waiting receivers.
    /// </summary>
    /// <param name="updater">Pure transformation receiving the current value and returning the next value.</param>
    /// <returns>The newly published value.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this sender has been disposed.</exception>
    public T SendModify(Func<T, T> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        return _state.SendModify(updater);
    }

    /// <summary>
    /// Creates a new <see cref="WatchReceiver{T}"/> subscribed at the current version.
    /// </summary>
    /// <returns>An independent <see cref="WatchReceiver{T}"/>.</returns>
    public WatchReceiver<T> Subscribe()
    {
        return new WatchReceiver<T>(_state, _state.ReadVersion());
    }

    /// <summary>
    /// Closes the watch channel and wakes all waiting receivers with <see langword="false"/>.
    /// Subsequent calls are safe no-ops.
    /// </summary>
    public void Dispose()
    {
        _state.Close();
    }
}
