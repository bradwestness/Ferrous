using Ferrous.Concurrency;
using Ferrous.Results;

namespace Ferrous.OrderBook;

public sealed class AccountState
{
    public long CashTicks { get; set; }

    public long Position { get; set; }

    public long TradeCount { get; set; }
}

public readonly record struct LedgerTotals(long TotalCashTicks, long TotalPosition, long TotalTrades);

/// <summary>
/// Sharded account ledger protected by per-account <see cref="Mutex{T}"/> guards
/// (zero-allocation stack-allocated <see cref="MutexGuard{T}"/>) and an
/// <see cref="AsyncMutex{T}"/> settlement log for async batching.
/// </summary>
public sealed class AccountLedger : IDisposable
{
    private readonly Mutex<AccountState>[] _accounts;
    private readonly AsyncMutex<List<TradeFill>> _settlementBuffer = new([]);
    private long _flushedTrades;

    public AccountLedger(int accountCount, long initialCashPerAccount, long initialPositionPerAccount)
    {
        _accounts = new Mutex<AccountState>[accountCount];
        for (int i = 0; i < accountCount; i++)
        {
            _accounts[i] = new Mutex<AccountState>(new AccountState
            {
                CashTicks = initialCashPerAccount,
                Position = initialPositionPerAccount,
            });
        }
    }

    public int AccountCount => _accounts.Length;

    public long FlushedTradeCount => Volatile.Read(ref _flushedTrades);

    /// <summary>
    /// Atomically settles a trade between buyer and seller using canonical lock ordering
    /// (lowest AccountId first) to prevent AB/BA deadlocks.
    /// </summary>
    public Result<long, MatchError> SettleTrade(TradeFill fill)
    {
        Option<long> notionalOpt = CheckedMath.CheckedMul(fill.Price.Value, fill.Qty.Value);
        if (!notionalOpt.TryGetValue(out long notional))
        {
            return Result.Err<long, MatchError>(MatchError.NotionalOverflow);
        }

        int buyerIdx = fill.Buyer.Value;
        int sellerIdx = fill.Seller.Value;

        if (buyerIdx == sellerIdx)
        {
            if (!_accounts.Get(buyerIdx).TryGetValue(out Mutex<AccountState>? selfAccount))
            {
                return Result.Err<long, MatchError>(MatchError.OrderNotFound);
            }

            using MutexGuard<AccountState> self = selfAccount.Lock();
            self.Value.TradeCount++;
            return Result.Ok<long, MatchError>(notional);
        }

        // Canonical lock ordering prevents AB/BA deadlocks across concurrent matching shards.
        int firstIdx = buyerIdx < sellerIdx ? buyerIdx : sellerIdx;
        int secondIdx = buyerIdx < sellerIdx ? sellerIdx : buyerIdx;

        if (!_accounts.Get(firstIdx).TryGetValue(out Mutex<AccountState>? firstAccount)
            || !_accounts.Get(secondIdx).TryGetValue(out Mutex<AccountState>? secondAccount))
        {
            return Result.Err<long, MatchError>(MatchError.OrderNotFound);
        }

        using MutexGuard<AccountState> first = firstAccount.Lock();
        using MutexGuard<AccountState> second = secondAccount.Lock();

        AccountState buyer = buyerIdx == firstIdx ? first.Value : second.Value;
        AccountState seller = sellerIdx == firstIdx ? first.Value : second.Value;

        buyer.CashTicks -= notional;
        buyer.Position += fill.Qty.Value;
        buyer.TradeCount++;

        seller.CashTicks += notional;
        seller.Position -= fill.Qty.Value;
        seller.TradeCount++;

        return Result.Ok<long, MatchError>(notional);
    }

    public async ValueTask RecordSettlementAsync(TradeFill fill, CancellationToken cancellationToken)
    {
        using AsyncMutexGuard<List<TradeFill>> guard = await _settlementBuffer.LockAsync(cancellationToken).ConfigureAwait(false);
        guard.Value.Add(fill);
    }

    public async ValueTask<int> FlushSettlementsAsync(CancellationToken cancellationToken)
    {
        using AsyncMutexGuard<List<TradeFill>> guard = await _settlementBuffer.LockAsync(cancellationToken).ConfigureAwait(false);
        int count = guard.Value.Count;
        if (count > 0)
        {
            guard.Value.Clear();
            Interlocked.Add(ref _flushedTrades, count);
        }

        return count;
    }

    public LedgerTotals ComputeTotals()
    {
        long totalCash = 0;
        long totalPosition = 0;
        long totalTrades = 0;

        foreach (Mutex<AccountState> account in _accounts)
        {
            using MutexGuard<AccountState> guard = account.Lock();
            totalCash += guard.Value.CashTicks;
            totalPosition += guard.Value.Position;
            totalTrades += guard.Value.TradeCount;
        }

        return new LedgerTotals(totalCash, totalPosition, totalTrades);
    }

    public void Dispose()
    {
        _settlementBuffer.Dispose();
    }
}
