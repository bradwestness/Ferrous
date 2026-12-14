namespace Ferrous.Concurrency;

/// <summary>
/// An independent subscriber to a <see cref="WatchChannel"/> that tracks its own last-seen version,
/// reads the latest snapshot without queueing stale updates, and awaits future changes with zero
/// steady-state heap allocations.
/// </summary>
/// <remarks>
/// Each <see cref="WatchReceiver{T}"/> instance is designed for a single consumer loop; call
/// <see cref="Clone"/> (or <see cref="WatchSender{T}.Subscribe"/>) to create an independent receiver
/// for each concurrent reader.
/// </remarks>
/// <typeparam name="T">The broadcast value type.</typeparam>
public sealed class WatchReceiver<T>
{
    private readonly WatchState<T> _state;
    internal ulong SeenVersionLocked;

    internal WatchReceiver(WatchState<T> state, ulong initialSeenVersion)
    {
        _state = state;
        SeenVersionLocked = initialSeenVersion;
    }

    /// <summary>Gets a value indicating whether a newer value has been published since this receiver last observed it.</summary>
    public bool HasChanged => _state.HasChanged(this);

    /// <summary>Gets a value indicating whether the owning <see cref="WatchSender{T}"/> has been disposed.</summary>
    public bool IsClosed => _state.IsClosed;

    /// <summary>
    /// Returns the latest published value without marking it as seen by this receiver.
    /// </summary>
    /// <returns>The latest published value.</returns>
    public T Borrow()
    {
        return _state.ReadCurrent();
    }

    /// <summary>
    /// Atomically reads the latest published value and marks the current version as seen.
    /// </summary>
    /// <returns>The latest published value.</returns>
    public T BorrowAndUpdate()
    {
        return _state.BorrowAndUpdate(this);
    }

    /// <summary>
    /// Marks the current value as unseen so the next <see cref="WaitForChangeAsync"/> returns
    /// <see langword="true"/> immediately (and immediately wakes any waiter currently pending on this receiver).
    /// </summary>
    public void MarkChanged()
    {
        _state.MarkChanged(this);
    }

    /// <summary>Marks the current version as already seen without reading the value.</summary>
    public void MarkUnchanged()
    {
        _state.MarkUnchanged(this);
    }

    /// <summary>Creates an independent clone of this receiver starting from the same seen version.</summary>
    /// <returns>A cloned <see cref="WatchReceiver{T}"/>.</returns>
    public WatchReceiver<T> Clone()
    {
        return _state.CloneReceiver(this);
    }

    /// <summary>
    /// Asynchronously waits until the sender publishes a version newer than this receiver's last seen
    /// version (returning <see langword="true"/> and marking the new version seen), or until the sender
    /// is disposed (returning <see langword="false"/>).
    /// </summary>
    /// <remarks>
    /// In consumer loops, call <see cref="BorrowAndUpdate"/> after <see cref="WaitForChangeAsync"/> returns
    /// <see langword="true"/> so any additional publish that arrived before resumption is coalesced cleanly
    /// instead of causing a redundant iteration.
    /// </remarks>
    /// <param name="cancellationToken">A token to observe while waiting for the next change.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> producing <see langword="true"/> if a new value is ready to
    /// read via <see cref="BorrowAndUpdate"/>, or <see langword="false"/> if the sender was closed with no unread updates.
    /// </returns>
    [MustUse("Await WaitForChangeAsync and check the bool result (false indicates the sender closed).")]
    public ValueTask<bool> WaitForChangeAsync(CancellationToken cancellationToken = default)
    {
        return _state.WaitForChangeAsync(this, cancellationToken);
    }
}
