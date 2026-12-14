using System.Runtime.ExceptionServices;

namespace Ferrous.Concurrency;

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
