using Ferrous.Concurrency;
using Ferrous.Guard;
using Ferrous.Results;

namespace Ferrous.OrderBook;

internal sealed class OrderBookState
{
    public SortedDictionary<long, Queue<RestingOrder>> Bids { get; } = new(Comparer<long>.Create(static (a, b) => b.CompareTo(a)));

    public SortedDictionary<long, Queue<RestingOrder>> Asks { get; } = [];

    public Dictionary<long, RestingOrder> Index { get; } = [];

    public long ExecutedVolume { get; set; }
}

internal sealed class RestingOrder(LimitOrder order)
{
    public OrderId Id { get; } = order.Id;

    public AccountId Account { get; } = order.Account;

    public SymbolId Symbol { get; } = order.Symbol;

    public OrderSide Side { get; } = order.Side;

    public PriceTicks Price { get; } = order.Price;

    public long RemainingQty { get; set; } = order.Qty.Value;

    public bool Canceled { get; set; }
}

/// <summary>
/// Per-symbol order book protected by <see cref="RwLock{T}"/> for concurrent market-data
/// snapshot reads and exclusive matching writes, with <see cref="ScopeGuard{TState}"/>
/// tracking in-flight operations.
/// </summary>
public sealed class SymbolOrderBook : IDisposable
{
    private readonly RwLock<OrderBookState> _book = new(new OrderBookState());
    private int _inFlightOps;

    public SymbolOrderBook(SymbolId symbol)
    {
        Symbol = symbol;
    }

    public SymbolId Symbol { get; }

    public int InFlightOperations => Volatile.Read(ref _inFlightOps);

    public Result<List<TradeFill>, MatchError> PlaceLimit(LimitOrder order)
    {
        Interlocked.Increment(ref _inFlightOps);
        using ScopeGuard<SymbolOrderBook> inFlightGuard = ScopeGuard.Defer(this, static b => Interlocked.Decrement(ref b._inFlightOps));

        if (order.Qty.Value <= 0)
        {
            return Result.Err<List<TradeFill>, MatchError>(MatchError.InvalidQuantity);
        }

        if (order.Price.Value <= 0)
        {
            return Result.Err<List<TradeFill>, MatchError>(MatchError.InvalidPrice);
        }

        var fills = new List<TradeFill>();
        using WriteGuard<OrderBookState> guard = _book.Write();
        OrderBookState state = guard.Value;

        long remaining = order.Qty.Value;
        SortedDictionary<long, Queue<RestingOrder>> contraBook = order.Side == OrderSide.Buy ? state.Asks : state.Bids;
        List<long>? emptyLevels = null;

        foreach (KeyValuePair<long, Queue<RestingOrder>> level in contraBook)
        {
            if (remaining == 0 || !PriceCrosses(order.Side, order.Price.Value, level.Key))
            {
                break;
            }

            Queue<RestingOrder> queue = level.Value;
            while (remaining > 0 && queue.Count > 0)
            {
                RestingOrder resting = queue.Peek();
                if (resting.Canceled || resting.RemainingQty == 0)
                {
                    _ = queue.Dequeue();
                    continue;
                }

                long fillQty = Math.Min(remaining, resting.RemainingQty);
                remaining -= fillQty;
                resting.RemainingQty -= fillQty;
                state.ExecutedVolume += fillQty;

                TradeFill fill = order.Side == OrderSide.Buy
                    ? new TradeFill(order.Id, resting.Id, order.Account, resting.Account, Symbol, new PriceTicks(level.Key), new Quantity(fillQty))
                    : new TradeFill(resting.Id, order.Id, resting.Account, order.Account, Symbol, new PriceTicks(level.Key), new Quantity(fillQty));
                fills.Add(fill);

                if (resting.RemainingQty == 0)
                {
                    _ = queue.Dequeue();
                    _ = state.Index.Remove(resting.Id.Value);
                }
            }

            if (queue.Count == 0)
            {
                emptyLevels ??= [];
                emptyLevels.Add(level.Key);
            }
        }

        if (emptyLevels is not null)
        {
            foreach (long price in emptyLevels)
            {
                _ = contraBook.Remove(price);
            }
        }

        if (remaining > 0)
        {
            var resting = new RestingOrder(order with { Qty = new Quantity(remaining) });
            SortedDictionary<long, Queue<RestingOrder>> ownBook = order.Side == OrderSide.Buy ? state.Bids : state.Asks;
            if (!ownBook.TryGetValue(order.Price.Value, out Queue<RestingOrder>? levelQueue))
            {
                levelQueue = new Queue<RestingOrder>();
                ownBook[order.Price.Value] = levelQueue;
            }

            levelQueue.Enqueue(resting);
            state.Index[order.Id.Value] = resting;
        }

        return Result.Ok<List<TradeFill>, MatchError>(fills);
    }

    public Result<OrderId, MatchError> CancelOrder(OrderId orderId)
    {
        Interlocked.Increment(ref _inFlightOps);
        using ScopeGuard<SymbolOrderBook> inFlightGuard = ScopeGuard.Defer(this, static b => Interlocked.Decrement(ref b._inFlightOps));

        using WriteGuard<OrderBookState> guard = _book.Write();
        OrderBookState state = guard.Value;

        if (!state.Index.Remove(orderId.Value, out RestingOrder? resting))
        {
            return Result.Err<OrderId, MatchError>(MatchError.OrderNotFound);
        }

        resting.Canceled = true;
        resting.RemainingQty = 0;
        return Result.Ok<OrderId, MatchError>(orderId);
    }

    public BookSnapshot TakeSnapshot()
    {
        using ReadGuard<OrderBookState> guard = _book.Read();
        OrderBookState state = guard.Value;

        long bestBid = 0;
        foreach (long price in state.Bids.Keys)
        {
            bestBid = price;
            break;
        }

        long bestAsk = 0;
        foreach (long price in state.Asks.Keys)
        {
            bestAsk = price;
            break;
        }

        return new BookSnapshot(
            Symbol,
            bestBid,
            bestAsk,
            state.Bids.Count,
            state.Asks.Count,
            state.ExecutedVolume);
    }

    public void Dispose()
    {
        _book.Dispose();
    }

    private static bool PriceCrosses(OrderSide incomingSide, long incomingPrice, long contraPrice)
    {
        return incomingSide == OrderSide.Buy
            ? incomingPrice >= contraPrice
            : incomingPrice <= contraPrice;
    }
}
