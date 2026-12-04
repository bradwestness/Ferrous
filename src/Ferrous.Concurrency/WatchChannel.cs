using System.Runtime.ExceptionServices;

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

internal sealed class WatchState<T>
{
    private const int MaxPooledNodes = 16;

    private readonly Lock _gate = new();
    private readonly ValueTaskSourcePool<bool> _sourcePool;
    private readonly WaiterNode?[] _nodePool = new WaiterNode?[MaxPooledNodes];
    private int _nodePoolCount;
    private T _value;
    private ulong _version;
    private bool _closed;
    private bool _inModify;
    private WaiterNode? _head;
    private WaiterNode? _tail;

    public WatchState(T initialValue, ValueTaskSourcePool<bool> sourcePool)
    {
        _value = initialValue;
        _sourcePool = sourcePool;
    }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    public T ReadCurrent()
    {
        lock (_gate)
        {
            return _value;
        }
    }

    public ulong ReadVersion()
    {
        lock (_gate)
        {
            return _version;
        }
    }

    public bool HasChanged(WatchReceiver<T> receiver)
    {
        lock (_gate)
        {
            return _version != receiver.SeenVersionLocked;
        }
    }

    public T BorrowAndUpdate(WatchReceiver<T> receiver)
    {
        lock (_gate)
        {
            receiver.SeenVersionLocked = _version;
            return _value;
        }
    }

    public void MarkUnchanged(WatchReceiver<T> receiver)
    {
        lock (_gate)
        {
            receiver.SeenVersionLocked = _version;
        }
    }

    public WatchReceiver<T> CloneReceiver(WatchReceiver<T> receiver)
    {
        lock (_gate)
        {
            return new WatchReceiver<T>(this, receiver.SeenVersionLocked);
        }
    }

    public void MarkChanged(WatchReceiver<T> receiver)
    {
        WaiterNode? detachedHead = null;
        lock (_gate)
        {
            WaiterNode? curr = _head;
            while (curr is not null)
            {
                WaiterNode? next = curr.Next;
                if (ReferenceEquals(curr.Receiver, receiver) && !curr.Done)
                {
                    RemoveLocked(curr);
                    curr.Done = true;
                    curr.Receiver = null;
                    curr.Next = detachedHead;
                    detachedHead = curr;
                }

                curr = next;
            }

            receiver.SeenVersionLocked = detachedHead is not null ? _version : ulong.MaxValue;
        }

        if (detachedHead is not null)
        {
            WakeBatch(detachedHead, result: true);
        }
    }

    public void Send(T value)
    {
        WaiterNode? batchHead;
        lock (_gate)
        {
            if (_inModify)
            {
                throw new InvalidOperationException("Cannot re-entrantly modify or close a WatchChannel from inside a SendModify updater.");
            }

            ObjectDisposedException.ThrowIf(_closed, typeof(WatchSender<T>));
            _value = value;
            _version = checked(_version + 1);
            batchHead = DetachAllWaitersLocked(advanceSeenVersion: true);
        }

        WakeBatch(batchHead, result: true);
    }

    public T SendModify(Func<T, T> updater)
    {
        WaiterNode? batchHead;
        T nextValue;
        lock (_gate)
        {
            if (_inModify)
            {
                throw new InvalidOperationException("Cannot re-entrantly modify or close a WatchChannel from inside a SendModify updater.");
            }

            ObjectDisposedException.ThrowIf(_closed, typeof(WatchSender<T>));
            _inModify = true;
            try
            {
                nextValue = updater(_value);
            }
            finally
            {
                _inModify = false;
            }

            _value = nextValue;
            _version = checked(_version + 1);
            batchHead = DetachAllWaitersLocked(advanceSeenVersion: true);
        }

        WakeBatch(batchHead, result: true);
        return nextValue;
    }

    public void Close()
    {
        WaiterNode? batchHead;
        lock (_gate)
        {
            if (_inModify)
            {
                throw new InvalidOperationException("Cannot re-entrantly modify or close a WatchChannel from inside a SendModify updater.");
            }

            if (_closed)
            {
                return;
            }

            _closed = true;
            batchHead = DetachAllWaitersLocked(advanceSeenVersion: false);
        }

        WakeBatch(batchHead, result: false);
    }

    public ValueTask<bool> WaitForChangeAsync(WatchReceiver<T> receiver, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        WaiterNode node;
        PooledValueTaskSource<bool> source;
        short token;
        bool canBeCanceled = cancellationToken.CanBeCanceled;

        lock (_gate)
        {
            if (_version != receiver.SeenVersionLocked)
            {
                receiver.SeenVersionLocked = _version;
                return ValueTask.FromResult(true);
            }

            if (_closed)
            {
                return ValueTask.FromResult(false);
            }

            source = _sourcePool.Rent(runContinuationsAsynchronously: true);
            token = source.Token;
            node = RentNodeLocked(canBeCanceled);
            node.Owner = this;
            node.Receiver = receiver;
            node.Source = source;
            node.Token = token;
            node.CancellationToken = cancellationToken;
            node.CanRecycle = !canBeCanceled;
            node.Done = false;
            EnqueueLocked(node);
        }

        if (canBeCanceled)
        {
            CancellationTokenRegistration reg = cancellationToken.UnsafeRegister(
                static state =>
                {
                    if (state is WaiterNode waiterNode)
                    {
                        waiterNode.Owner?.CancelWaiter(waiterNode, waiterNode.CancellationToken);
                    }
                },
                node);

            bool alreadyDone;
            lock (_gate)
            {
                alreadyDone = node.Done;
                if (!alreadyDone)
                {
                    node.Registration = reg;
                }
            }

            if (alreadyDone)
            {
                _ = reg.Unregister();
            }
        }

        return source.AsValueTask(token);
    }

    private void CancelWaiter(WaiterNode node, CancellationToken cancellationToken)
    {
        PooledValueTaskSource<bool>? source = null;
        short token = 0;

        lock (_gate)
        {
            if (node.Done)
            {
                return;
            }

            node.Done = true;
            RemoveLocked(node);
            source = node.Source;
            token = node.Token;
            node.Source = null;
            node.Receiver = null;
            node.Owner = null;
        }

        if (source is not null)
        {
            _ = source.TrySetCanceled(token, cancellationToken);
        }
    }

    private WaiterNode? DetachAllWaitersLocked(bool advanceSeenVersion)
    {
        WaiterNode? detachedHead = null;
        while (_head is { } node)
        {
            RemoveLocked(node);
            if (!node.Done)
            {
                node.Done = true;
                if (advanceSeenVersion && node.Receiver is { } rx)
                {
                    rx.SeenVersionLocked = _version;
                }

                node.Receiver = null;
                node.Next = detachedHead;
                detachedHead = node;
            }
        }

        return detachedHead;
    }

    private void WakeBatch(WaiterNode? batchHead, bool result)
    {
        List<Exception>? exceptions = null;
        WaiterNode? current = batchHead;
        while (current is not null)
        {
            WaiterNode? next = current.Next;
            current.Next = null;

            CancellationTokenRegistration reg = current.Registration;
            current.Registration = default;
            _ = reg.Unregister();

            PooledValueTaskSource<bool>? source = current.Source;
            short token = current.Token;
            current.Source = null;
            current.Owner = null;
            current.CancellationToken = default;

            if (current.CanRecycle)
            {
                ReturnNode(current);
            }

            if (source is not null)
            {
                try
                {
                    _ = source.TrySetResult(token, result);
                }
                catch (Exception ex)
                {
                    exceptions ??= [];
                    exceptions.Add(ex);
                }
            }

            current = next;
        }

        if (exceptions is not null)
        {
            if (exceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
            }

            throw new AggregateException(exceptions);
        }
    }

    private WaiterNode RentNodeLocked(bool canBeCanceled)
    {
        if (!canBeCanceled && _nodePoolCount > 0)
        {
            _nodePoolCount--;
            WaiterNode? pooled = _nodePool[_nodePoolCount];
            _nodePool[_nodePoolCount] = null;
            if (pooled is not null)
            {
                return pooled;
            }
        }

        return new WaiterNode();
    }

    private void ReturnNode(WaiterNode node)
    {
        lock (_gate)
        {
            if (_nodePoolCount < _nodePool.Length)
            {
                _nodePool[_nodePoolCount] = node;
                _nodePoolCount++;
            }
        }
    }

    private void EnqueueLocked(WaiterNode node)
    {
        node.Prev = _tail;
        node.Next = null;
        if (_tail is not null)
        {
            _tail.Next = node;
        }
        else
        {
            _head = node;
        }

        _tail = node;
    }

    private void RemoveLocked(WaiterNode node)
    {
        if (node.Prev is not null)
        {
            node.Prev.Next = node.Next;
        }
        else if (ReferenceEquals(_head, node))
        {
            _head = node.Next;
        }

        if (node.Next is not null)
        {
            node.Next.Prev = node.Prev;
        }
        else if (ReferenceEquals(_tail, node))
        {
            _tail = node.Prev;
        }

        node.Prev = null;
        node.Next = null;
    }

    private sealed class WaiterNode
    {
        public WatchState<T>? Owner;
        public WatchReceiver<T>? Receiver;
        public PooledValueTaskSource<bool>? Source;
        public short Token;
        public CancellationToken CancellationToken;
        public CancellationTokenRegistration Registration;
        public WaiterNode? Prev;
        public WaiterNode? Next;
        public bool CanRecycle;
        public bool Done;
    }
}
