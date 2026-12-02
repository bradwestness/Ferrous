using Ferrous.Concurrency;
using Ferrous.Results;

namespace Ferrous.OrderBook;

public sealed class EngineMetrics
{
    public long OrdersProcessed { get; set; }

    public long TradesExecuted { get; set; }

    public long OrdersCanceled { get; set; }

    public long OrdersRejected { get; set; }

    public long TotalNotionalTicks { get; set; }
}

public readonly record struct LoadTestConfig(
    int SymbolCount,
    int AccountCount,
    int ProducerCount,
    int OrdersPerProducer,
    int SnapshotReaders,
    int MetricsReaders,
    int ChannelCapacity);

public readonly record struct LoadTestReport(
    long TotalOrdersSent,
    long OrdersProcessed,
    long TradesExecuted,
    long OrdersCanceled,
    long OrdersRejected,
    long MarketEventsPublished,
    long MarketEventsReceived,
    long SnapshotsTaken,
    long MetricsReads,
    long FlushedSettlements,
    LedgerTotals InitialTotals,
    LedgerTotals FinalTotals,
    int RemainingInFlightOps,
    TimeSpan Elapsed,
    long AllocatedBytes);

/// <summary>
/// High-throughput concurrent order matching engine exercising <see cref="TaskScope"/>,
/// <see cref="TypedChannel"/>, <see cref="OnceLock{T}"/>, <see cref="RwLock{T}"/>,
/// <see cref="AsyncRwLock{T}"/>, <see cref="Mutex{T}"/>, and <see cref="AsyncMutex{T}"/>.
/// </summary>
public sealed class MatchingEngine : IDisposable
{
    private readonly int _symbolCount;
    private readonly OnceLock<SymbolOrderBook[]> _books = new();
    private readonly AccountLedger _ledger;
    private readonly AsyncRwLock<EngineMetrics> _metrics = new(new EngineMetrics());

    public MatchingEngine(int symbolCount, int accountCount, long initialCashPerAccount, long initialPositionPerAccount)
    {
        _symbolCount = symbolCount;
        _ledger = new AccountLedger(accountCount, initialCashPerAccount, initialPositionPerAccount);
    }

    public SymbolOrderBook[] Books => _books.GetOrInit(() =>
    {
        var arr = new SymbolOrderBook[_symbolCount];
        for (int i = 0; i < _symbolCount; i++)
        {
            arr[i] = new SymbolOrderBook(new SymbolId(i));
        }

        return arr;
    });

    public async Task<LoadTestReport> RunLoadAsync(LoadTestConfig config, CancellationToken cancellationToken = default)
    {
        LedgerTotals initialTotals = _ledger.ComputeTotals();
        long allocStart = GC.GetTotalAllocatedBytes(precise: false);
        long startTs = System.Diagnostics.Stopwatch.GetTimestamp();

        var ingressSenders = new ChannelSender<OrderCommand>[config.SymbolCount];
        var ingressReceivers = new ChannelReceiver<OrderCommand>[config.SymbolCount];
        for (int s = 0; s < config.SymbolCount; s++)
        {
            (ChannelSender<OrderCommand> tx, ChannelReceiver<OrderCommand> rx) =
                TypedChannel.CreateBounded<OrderCommand>(config.ChannelCapacity);
            ingressSenders[s] = tx;
            ingressReceivers[s] = rx;
        }

        (ChannelSender<MarketEvent> eventTx, ChannelReceiver<MarketEvent> eventRx) =
            TypedChannel.CreateBounded<MarketEvent>(config.ChannelCapacity * 4);

        long eventsPublished = 0;
        long eventsReceived = 0;
        long snapshotsTaken = 0;
        long metricsReads = 0;
        long nextOrderId = 0;

        using var backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await TaskScope.RunAsync(async scope =>
        {
            // 1. Market data subscriber draining fan-out channel
            Task subscriberTask = scope.Spawn(async ct =>
            {
                await foreach (MarketEvent _ in eventRx.ReceiveAllAsync(ct).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref eventsReceived);
                }
            });

            // 2. Concurrent RwLock snapshot readers (simulating market-data feeds)
            for (int r = 0; r < config.SnapshotReaders; r++)
            {
                int readerId = r;
                _ = scope.Spawn(async ct =>
                {
                    SymbolOrderBook[] books = Books;
                    while (!backgroundCts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        SymbolOrderBook book = books[readerId % books.Length];
                        BookSnapshot snap = book.TakeSnapshot();
                        if (snap.BestBid > 0 && snap.BestAsk > 0 && snap.BestBid > snap.BestAsk)
                        {
                            throw new InvalidOperationException(
                                $"Crossed book invariant violated on symbol {snap.Symbol.Value}: bid={snap.BestBid} > ask={snap.BestAsk}");
                        }

                        Interlocked.Increment(ref snapshotsTaken);
                        await Task.Yield();
                    }
                });
            }

            // 3. Concurrent AsyncRwLock risk/metrics readers
            for (int m = 0; m < config.MetricsReaders; m++)
            {
                _ = scope.Spawn(async ct =>
                {
                    while (!backgroundCts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        using AsyncReadGuard<EngineMetrics> guard = await _metrics.ReadAsync(ct).ConfigureAwait(false);
                        if (guard.Value.OrdersProcessed < 0 || guard.Value.TradesExecuted < 0)
                        {
                            throw new InvalidOperationException("Negative metrics invariant violated.");
                        }

                        Interlocked.Increment(ref metricsReads);
                        await Task.Yield();
                    }
                });
            }

            // 4. Async settlement flusher exercising AsyncMutex<List<TradeFill>>
            _ = scope.Spawn(async ct =>
            {
                while (!backgroundCts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _ = await _ledger.FlushSettlementsAsync(ct).ConfigureAwait(false);
                    await Task.Delay(1, ct).ConfigureAwait(false);
                }
            });

            // 5. Per-symbol matching engine shard workers
            Task[] matcherTasks = new Task[config.SymbolCount];
            for (int s = 0; s < config.SymbolCount; s++)
            {
                int symbolIdx = s;
                ChannelReceiver<OrderCommand> rx = ingressReceivers[s];
                matcherTasks[s] = scope.Spawn(ct => RunMatcherShardAsync(
                    symbolIdx,
                    rx,
                    eventTx,
                    () => Interlocked.Increment(ref eventsPublished),
                    ct));
            }

            // 6. High-throughput order producers
            Task[] producerTasks = new Task[config.ProducerCount];
            for (int p = 0; p < config.ProducerCount; p++)
            {
                int producerId = p;
                producerTasks[p] = scope.Spawn(async ct =>
                {
                    var rng = new Random(42_000 + producerId);
                    long lastOrderId = 0;
                    int lastSymbol = 0;

                    for (int i = 0; i < config.OrdersPerProducer; i++)
                    {
                        if (lastOrderId > 0 && rng.Next(10) == 0)
                        {
                            var cancelCmd = OrderCommand.Cancel(new SymbolId(lastSymbol), new OrderId(lastOrderId));
                            await ingressSenders[lastSymbol].SendAsync(cancelCmd, ct).ConfigureAwait(false);
                            lastOrderId = 0;
                            continue;
                        }

                        int symbolIdx = rng.Next(config.SymbolCount);
                        int accountIdx = rng.Next(config.AccountCount);
                        OrderSide side = (rng.Next(2) == 0) ? OrderSide.Buy : OrderSide.Sell;
                        long price = 10_000 + rng.Next(-25, 26);
                        long qty = 1 + rng.Next(1, 20);
                        long orderId = Interlocked.Increment(ref nextOrderId);

                        var order = new LimitOrder(
                            new OrderId(orderId),
                            new AccountId(accountIdx),
                            new SymbolId(symbolIdx),
                            side,
                            new PriceTicks(price),
                            new Quantity(qty));

                        await ingressSenders[symbolIdx].SendAsync(OrderCommand.Place(order), ct).ConfigureAwait(false);
                        lastOrderId = orderId;
                        lastSymbol = symbolIdx;
                    }
                });
            }

            // Wait for producers -> close ingress -> wait for matchers -> close fan-out -> drain subscriber
            await Task.WhenAll(producerTasks).ConfigureAwait(false);
            foreach (ChannelSender<OrderCommand> tx in ingressSenders)
            {
                tx.Complete();
            }

            await Task.WhenAll(matcherTasks).ConfigureAwait(false);
            eventTx.Complete();
            await subscriberTask.ConfigureAwait(false);

            // Stop background readers & flush final settlements cleanly
            await backgroundCts.CancelAsync().ConfigureAwait(false);
            _ = await _ledger.FlushSettlementsAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startTs);
        long allocBytes = GC.GetTotalAllocatedBytes(precise: false) - allocStart;

        int remainingInFlight = 0;
        foreach (SymbolOrderBook book in Books)
        {
            remainingInFlight += book.InFlightOperations;
        }

        EngineMetrics finalMetrics;
        using (AsyncReadGuard<EngineMetrics> mGuard = await _metrics.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            finalMetrics = new EngineMetrics
            {
                OrdersProcessed = mGuard.Value.OrdersProcessed,
                TradesExecuted = mGuard.Value.TradesExecuted,
                OrdersCanceled = mGuard.Value.OrdersCanceled,
                OrdersRejected = mGuard.Value.OrdersRejected,
                TotalNotionalTicks = mGuard.Value.TotalNotionalTicks,
            };
        }

        return new LoadTestReport(
            TotalOrdersSent: (long)config.ProducerCount * config.OrdersPerProducer,
            OrdersProcessed: finalMetrics.OrdersProcessed,
            TradesExecuted: finalMetrics.TradesExecuted,
            OrdersCanceled: finalMetrics.OrdersCanceled,
            OrdersRejected: finalMetrics.OrdersRejected,
            MarketEventsPublished: Volatile.Read(ref eventsPublished),
            MarketEventsReceived: Volatile.Read(ref eventsReceived),
            SnapshotsTaken: Volatile.Read(ref snapshotsTaken),
            MetricsReads: Volatile.Read(ref metricsReads),
            FlushedSettlements: _ledger.FlushedTradeCount,
            InitialTotals: initialTotals,
            FinalTotals: _ledger.ComputeTotals(),
            RemainingInFlightOps: remainingInFlight,
            Elapsed: elapsed,
            AllocatedBytes: allocBytes);
    }

    public void Dispose()
    {
        if (_books.TryGet(out SymbolOrderBook[]? books))
        {
            foreach (SymbolOrderBook book in books)
            {
                book.Dispose();
            }
        }

        _ledger.Dispose();
        _metrics.Dispose();
    }

    private async Task RunMatcherShardAsync(
        int symbolIdx,
        ChannelReceiver<OrderCommand> ingress,
        ChannelSender<MarketEvent> eventTx,
        Action onEventPublished,
        CancellationToken ct)
    {
        SymbolOrderBook book = Books[symbolIdx];
        long localProcessed = 0;
        long localTrades = 0;
        long localCanceled = 0;
        long localRejected = 0;
        long localNotional = 0;

        await foreach (OrderCommand cmd in ingress.ReceiveAllAsync(ct).ConfigureAwait(false))
        {
            localProcessed++;
            if (cmd.TryGetPlace(out LimitOrder order))
            {
                Result<List<TradeFill>, MatchError> result = book.PlaceLimit(order);
                if (result.TryGetOk(out List<TradeFill>? fills))
                {
                    await eventTx.SendAsync(MarketEvent.Accepted(order.Id, order.Symbol), ct).ConfigureAwait(false);
                    onEventPublished();

                    foreach (TradeFill fill in fills)
                    {
                        Result<long, MatchError> settled = _ledger.SettleTrade(fill);
                        if (settled.TryGetOk(out long notional))
                        {
                            localTrades++;
                            localNotional += notional;
                            await _ledger.RecordSettlementAsync(fill, ct).ConfigureAwait(false);
                            await eventTx.SendAsync(MarketEvent.Filled(fill), ct).ConfigureAwait(false);
                            onEventPublished();
                        }
                    }
                }
                else if (result.TryGetErr(out MatchError err))
                {
                    localRejected++;
                    await eventTx.SendAsync(MarketEvent.Rejected(order.Id, err), ct).ConfigureAwait(false);
                    onEventPublished();
                }
            }
            else if (cmd.TryGetCancel(out SymbolId sym, out OrderId orderId))
            {
                Result<OrderId, MatchError> cancelResult = book.CancelOrder(orderId);
                if (cancelResult.IsOk)
                {
                    localCanceled++;
                    await eventTx.SendAsync(MarketEvent.Canceled(orderId, sym), ct).ConfigureAwait(false);
                    onEventPublished();
                }
            }

            if ((localProcessed & 255) == 0)
            {
                await FlushMetricsAsync(localProcessed, localTrades, localCanceled, localRejected, localNotional, ct)
                    .ConfigureAwait(false);
                localProcessed = 0;
                localTrades = 0;
                localCanceled = 0;
                localRejected = 0;
                localNotional = 0;
            }
        }

        if (localProcessed > 0)
        {
            await FlushMetricsAsync(localProcessed, localTrades, localCanceled, localRejected, localNotional, ct)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask FlushMetricsAsync(
        long processed,
        long trades,
        long canceled,
        long rejected,
        long notional,
        CancellationToken ct)
    {
        using AsyncWriteGuard<EngineMetrics> guard = await _metrics.WriteAsync(ct).ConfigureAwait(false);
        guard.Value.OrdersProcessed += processed;
        guard.Value.TradesExecuted += trades;
        guard.Value.OrdersCanceled += canceled;
        guard.Value.OrdersRejected += rejected;
        guard.Value.TotalNotionalTicks += notional;
    }
}
