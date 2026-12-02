using Ferrous;

namespace Ferrous.OrderBook;

[Newtype(typeof(long))]
public readonly partial struct OrderId;

[Newtype(typeof(int))]
public readonly partial struct AccountId;

[Newtype(typeof(int))]
public readonly partial struct SymbolId;

[Newtype(typeof(long))]
public readonly partial struct PriceTicks;

[Newtype(typeof(long))]
public readonly partial struct Quantity;

public enum OrderSide
{
    Buy = 0,
    Sell = 1,
}

public enum MatchError
{
    InvalidQuantity = 0,
    InvalidPrice = 1,
    NotionalOverflow = 2,
    OrderNotFound = 3,
}

public readonly record struct LimitOrder(
    OrderId Id,
    AccountId Account,
    SymbolId Symbol,
    OrderSide Side,
    PriceTicks Price,
    Quantity Qty);

public readonly record struct TradeFill(
    OrderId BuyOrderId,
    OrderId SellOrderId,
    AccountId Buyer,
    AccountId Seller,
    SymbolId Symbol,
    PriceTicks Price,
    Quantity Qty);

public readonly record struct BookSnapshot(
    SymbolId Symbol,
    long BestBid,
    long BestAsk,
    int BidLevels,
    int AskLevels,
    long ExecutedVolume);

[DiscriminatedUnion]
public readonly partial struct OrderCommand
{
    public static partial OrderCommand Place(LimitOrder order);

    public static partial OrderCommand Cancel(SymbolId symbol, OrderId orderId);
}

[DiscriminatedUnion]
public readonly partial struct MarketEvent
{
    public static partial MarketEvent Accepted(OrderId orderId, SymbolId symbol);

    public static partial MarketEvent Filled(TradeFill fill);

    public static partial MarketEvent Canceled(OrderId orderId, SymbolId symbol);

    public static partial MarketEvent Rejected(OrderId orderId, MatchError reason);
}
