using System.Globalization;
using Ferrous.OrderBook;

int ordersPerProducer = 20_000;
if (args.Length >= 2 && string.Equals(args[0], "--orders", StringComparison.Ordinal))
{
    if (int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
    {
        ordersPerProducer = parsed;
    }
}

int unobservedExceptions = 0;
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    Interlocked.Increment(ref unobservedExceptions);
    e.SetObserved();
};

var config = new LoadTestConfig(
    SymbolCount: 8,
    AccountCount: 64,
    ProducerCount: 16,
    OrdersPerProducer: ordersPerProducer,
    SnapshotReaders: 8,
    MetricsReaders: 4,
    ChannelCapacity: 256);

Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"Ferrous.OrderBook High-Throughput Stress Runner ({System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription})"));
Console.WriteLine(string.Create(
    CultureInfo.InvariantCulture,
    $"Config: {config.ProducerCount} producers x {config.OrdersPerProducer:N0} cmds = {(long)config.ProducerCount * config.OrdersPerProducer:N0} commands across {config.SymbolCount} symbols, {config.AccountCount} accounts"));

using var engine = new MatchingEngine(
    symbolCount: config.SymbolCount,
    accountCount: config.AccountCount,
    initialCashPerAccount: 1_000_000_000L,
    initialPositionPerAccount: 1_000_000L);

LoadTestReport report = await engine.RunLoadAsync(config).ConfigureAwait(false);

GC.Collect();
GC.WaitForPendingFinalizers();

double seconds = Math.Max(report.Elapsed.TotalSeconds, 0.0001);
double ordersPerSec = report.OrdersProcessed / seconds;
double eventsPerSec = report.MarketEventsReceived / seconds;
double bytesPerOrder = report.OrdersProcessed > 0 ? (double)report.AllocatedBytes / report.OrdersProcessed : 0;

Console.WriteLine();
Console.WriteLine("=== Throughput & Resource Summary ===");
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Elapsed:             {report.Elapsed.TotalMilliseconds:F1} ms"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Commands processed:  {report.OrdersProcessed:N0} ({ordersPerSec:N0} cmds/sec)"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Trades executed:     {report.TradesExecuted:N0}"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Orders canceled:     {report.OrdersCanceled:N0}"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Market events:       {report.MarketEventsReceived:N0} ({eventsPerSec:N0} events/sec)"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"RwLock snapshots:    {report.SnapshotsTaken:N0}"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"AsyncRwLock reads:   {report.MetricsReads:N0}"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Allocated / cmd:     {bytesPerOrder:F1} B"));

Console.WriteLine();
Console.WriteLine("=== Invariant Verification ===");

var violations = new List<string>();
if (report.TotalOrdersSent != report.OrdersProcessed)
{
    violations.Add($"Order count mismatch: sent={report.TotalOrdersSent}, processed={report.OrdersProcessed}");
}

if (report.MarketEventsPublished != report.MarketEventsReceived)
{
    violations.Add($"Market event loss: published={report.MarketEventsPublished}, received={report.MarketEventsReceived}");
}

if (report.InitialTotals.TotalCashTicks != report.FinalTotals.TotalCashTicks)
{
    violations.Add($"Cash conservation violated: initial={report.InitialTotals.TotalCashTicks}, final={report.FinalTotals.TotalCashTicks}");
}

if (report.InitialTotals.TotalPosition != report.FinalTotals.TotalPosition)
{
    violations.Add($"Position conservation violated: initial={report.InitialTotals.TotalPosition}, final={report.FinalTotals.TotalPosition}");
}

if (report.FlushedSettlements != report.TradesExecuted)
{
    violations.Add($"Settlement flush mismatch: trades={report.TradesExecuted}, flushed={report.FlushedSettlements}");
}

if (report.RemainingInFlightOps != 0)
{
    violations.Add($"ScopeGuard leak: remaining in-flight ops={report.RemainingInFlightOps}");
}

if (Volatile.Read(ref unobservedExceptions) != 0)
{
    violations.Add($"Unobserved task exceptions detected: {unobservedExceptions}");
}

if (violations.Count > 0)
{
    foreach (string v in violations)
    {
        Console.Error.WriteLine($"FAIL: {v}");
    }

    return 1;
}

Console.WriteLine("PASS: Conservation of cash & positions verified (0 drift)");
Console.WriteLine("PASS: Zero dropped/duplicated commands or market events");
Console.WriteLine("PASS: Zero leaked ScopeGuard/RwLock/Mutex/AsyncMutex resources");
Console.WriteLine("PASS: Zero unobserved task exceptions");
return 0;
