namespace Ferrous.Concurrency;

internal interface IWaiterQueueNode<TNode>
    where TNode : class, IWaiterQueueNode<TNode>
{
    TNode? Prev { get; set; }

    TNode? Next { get; set; }

    bool InQueue { get; set; }
}

internal struct WaiterQueue<TNode>
    where TNode : class, IWaiterQueueNode<TNode>
{
    public TNode? Head;
    public TNode? Tail;

    public readonly bool IsEmpty => Head is null;

    public void Enqueue(TNode waiter)
    {
        waiter.Prev = Tail;
        waiter.Next = null;
        waiter.InQueue = true;

        if (Tail is not null)
        {
            Tail.Next = waiter;
        }
        else
        {
            Head = waiter;
        }

        Tail = waiter;
    }

    public void Remove(TNode waiter)
    {
        if (!waiter.InQueue)
        {
            return;
        }

        TNode? prev = waiter.Prev;
        TNode? next = waiter.Next;

        if (prev is not null)
        {
            prev.Next = next;
        }
        else
        {
            Head = next;
        }

        if (next is not null)
        {
            next.Prev = prev;
        }
        else
        {
            Tail = prev;
        }

        waiter.Prev = null;
        waiter.Next = null;
        waiter.InQueue = false;
    }
}

internal interface IPooledWaiterNode<TNode>
    where TNode : class, IPooledWaiterNode<TNode>
{
    TNode? PoolNext { get; set; }
}

internal struct WaiterPool<TNode>
    where TNode : class, IPooledWaiterNode<TNode>
{
    private TNode? _head;
    private int _count;

    public bool TryPop(out TNode? node)
    {
        TNode? head = _head;
        if (head is null)
        {
            node = null;
            return false;
        }

        _head = head.PoolNext;
        head.PoolNext = null;
        _count--;
        node = head;
        return true;
    }

    public void TryPush(TNode node, int maxCapacity)
    {
        if (_count >= maxCapacity)
        {
            return;
        }

        node.PoolNext = _head;
        _head = node;
        _count++;
    }

    public void Clear()
    {
        _head = null;
        _count = 0;
    }
}
