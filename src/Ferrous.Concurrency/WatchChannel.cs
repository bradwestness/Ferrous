namespace Ferrous.Concurrency;

/// <summary>
/// Factory methods for creating single-writer, multi-reader latest-value broadcast channels
/// inspired by Rust's <c>tokio::sync::watch</c>.
/// </summary>
public static class WatchChannel
{
    /// <summary>
    /// Creates a new <see cref="WatchSender{T}"/> and initial <see cref="WatchReceiver{T}"/>
    /// initialized to <paramref name="initialValue"/>.
    /// </summary>
    /// <typeparam name="T">The broadcast value type.</typeparam>
    /// <param name="initialValue">The initial value immediately readable via <see cref="WatchReceiver{T}.Borrow"/>.</param>
    /// <param name="waiterPool">
    /// Optional bounded <see cref="ValueTaskSourcePool{T}"/> for waiter completion sources
    /// (defaults to <see cref="ValueTaskSourcePool{T}.Shared"/>; pass an isolated pool in deterministic simulation tests).
    /// </param>
    /// <returns>The paired sender and initial receiver.</returns>
    public static (WatchSender<T> Sender, WatchReceiver<T> Receiver) Create<T>(
        T initialValue,
        ValueTaskSourcePool<bool>? waiterPool = null)
    {
        var state = new WatchState<T>(initialValue, waiterPool ?? ValueTaskSourcePool<bool>.Shared);
        return (new WatchSender<T>(state), new WatchReceiver<T>(state, initialSeenVersion: 0));
    }
}
