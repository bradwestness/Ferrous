# Concurrency & Analyzers (`Ferrous.Concurrency` + `Ferrous.Concurrency.Analyzers`)

> **What are Data-Owning Mutexes, `Send` / `!Send`, and Structured Concurrency?** In vanilla C#, a `Lock` sits *beside* the data it protects, so it's easy to forget `lock (_gate)`. A **data-owning `Mutex<T>`** wraps the data directly so you can only touch it while holding the lock. **`!Send`** (`[ThreadConfined]`) marks values that aren't safe to move across threads (like `DbContext` or `List<T>`), and **structured concurrency** (`TaskScope`) guarantees child tasks never outlive their parent scope. *(New to Rust terminology? See [[Rust Concepts for C# Developers|Concepts-Glossary]].)*

`Ferrous.Concurrency` brings Rust's **data-owning `Mutex<T>`** and **`AsyncMutex<T>`** (compiled with `.NET 11` `runtime-async=on`) to .NET, paired with `Ferrous.Concurrency.Analyzers` (`FE0500`–`FE0508`) to catch data races, `!Send` captures, premature resource disposal, lock-order deadlocks, dropped `CancellationToken`s, `ValueTask` UB, and uncancellable async loops at compile time.

---

## Data-Owning Locks (`Mutex<T>` & `AsyncMutex<T>`)

In vanilla .NET, a `Lock` or `SemaphoreSlim` sits alongside the data it protects—nothing in the type system binds them together, so a later maintainer can easily add a read path that forgets to take the lock:

```csharp
// Vanilla C#: lock and data are completely decoupled
public sealed class MetricsStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _counts = new();

    public void Increment(string key)
    {
        lock (_gate)
        {
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
        }
    }

    // Easy mistake: forgot `lock (_gate)` — compiles cleanly, races under load.
    public long GetCount(string key) => _counts.GetValueOrDefault(key);
}
```

With `Ferrous.Concurrency`, `Mutex<T>` **owns** the `Dictionary<string, long>`. It is syntactically impossible to touch `_counts` without first acquiring a stack-allocated `ref struct MutexGuard<T>`:

```csharp
using Ferrous.Concurrency;

public sealed class MetricsStore
{
    private readonly Mutex<Dictionary<string, long>> _counts = new(new());

    public void Increment(string key)
    {
        using var guard = _counts.Lock();
        guard.Value[key] = guard.Value.GetValueOrDefault(key) + 1;
    }

    public long GetCount(string key)
    {
        using var guard = _counts.Lock();
        return guard.Value.GetValueOrDefault(key);
    }
}
```

- Because `MutexGuard<T>` is a `ref struct`, **C# itself refuses to compile** if you try to hold it across an `await` (`CS4007`), box it, or capture it in a lambda (`CS8175`).
- Because `Lock()` and `MutexGuard<T>` are marked `[MustUse]`, forgetting `using var guard = ...` triggers `FE0001`, and copying any sync or async guard struct by value triggers `FE0205`.
- **Disposal note:** `Mutex<T>` intentionally does **not** implement `IDisposable` because it wraps .NET's `System.Threading.Lock` (zero unmanaged resources and no async waiter queue), so classes holding a `private readonly Mutex<T>` field don't need boilerplate `IDisposable` implementations under `FE0419`/`FE0434`/`CA2213`. By contrast, `AsyncMutex<T>`, `AsyncRwLock<T>` (which fault queued async waiters on `Dispose()`), and `RwLock<T>` (backed by `ReaderWriterLockSlim`) implement `IDisposable`.
- When you *do* need to hold a lock across an `await` (e.g., refreshing an OAuth token over HTTP), use **`AsyncMutex<T>`**, which has a zero-allocation uncontended `ValueTask` fast path and compiles with `.NET 11` `runtime-async=on`:

```csharp
private readonly AsyncMutex<AuthToken> _token = new(AuthToken.Empty);

public async ValueTask<AuthToken> GetValidTokenAsync(CancellationToken ct)
{
    using var guard = await _token.LockAsync(ct);
    if (guard.Value.IsExpired)
    {
        guard.Value = await FetchNewTokenAsync(ct);
    }

    return guard.Value;
}
```

---

## Thread-Safety Analyzers (`FE0500` & `FE0501`)

Vanilla .NET lets you capture a non-thread-safe `DbContext`, `List<T>`, or UI-bound service inside `Task.Run(...)` or `Parallel.ForEach(...)`, and lets you declare `static readonly Dictionary<string, Session>` globals that race across concurrent requests:

```csharp
// Vanilla C#: compiles with zero warnings, fails intermittently under concurrency
public static class SessionCache
{
    public static readonly Dictionary<string, string> Active = new(); // Data race
}

public async Task ProcessOrdersAsync(AppDbContext db, List<Order> results)
{
    await Task.Run(() => results.Add(db.Orders.First())); // Concurrent DbContext + List<T> corruption
}
```

`Ferrous.Concurrency.Analyzers` brings Rust's `Send` boundary and `static mut` discipline to C#:

- **`FE0500`** flags captures of `[ThreadConfined]` types, `DbContext`/`StringBuilder`/`Memory<T>`, and mutated or escaped captures of thread-unsafe collections (`List<T>`, `Dictionary<K, V>`, `HashSet<T>`, etc.) across `Task.Run`, `Parallel.*`, `ThreadPool.QueueUserWorkItem`, `ChannelWriter`, and `new Thread(...)` (while allowing read-only collection captures and `this` captures of synchronized services).
- **`FE0501`** flags unsynchronized mutable `static` fields/properties and public `static readonly` mutable collections/arrays (exempting `[ThreadStatic]`, `Mutex<T>` / `Concurrent*` / `Immutable*` / `Frozen*`, non-public `Interlocked`/`Volatile`-only primitives, and non-public read-only lookup tables that are never mutated or escaped).

```csharp
[ThreadConfined]
public sealed class UiDispatcher { }

// error/warning FE0500: cannot send thread-confined value 'dispatcher' of type 'UiDispatcher'
//   across thread boundary 'Task.Run'; help: wrap it in 'Mutex<T>' / 'AsyncMutex<T>',
//   use a thread-safe collection, or copy immutable data before dispatching
```

---

## Diagnostics

| ID | Default | Description |
| :--- | :---: | :--- |
| **`FE0500`** | Warning | Thread-confined (`[ThreadConfined]` / `!Send`, transitive `!Send` fields, or thread-unsafe collection/`DbContext`) or unsynchronized mutable local captured across `Task.Run`, `TaskFactory.StartNew`, `Parallel.*`, `ThreadPool.QueueUserWorkItem`, `ChannelWriter.WriteAsync`/`TryWrite`, or `new Thread(...)`. |
| **`FE0501`** | Warning | Unsynchronized mutable `static` field or property (non-`readonly` `static` field, mutable `static` property, or `static readonly` mutable collection/array without `[ThreadStatic]`). |
| **`FE0502`** | Warning | Synchronous lock (`Monitor`, `ReaderWriterLockSlim`, `SpinLock`, `Mutex`, `System.Threading.Lock`, or a lease releasing one) held across an `await` point—including locks acquired or released via same-compilation helper methods (`clippy::await_holding_lock`). Async-safe gates (`SemaphoreSlim`, `AsyncMutex<T>`) are allowed. |
| **`FE0503`** | Warning | Detached `Task.Run(...)` called inside a method with an active `TaskScope` in scope (suggests `scope.Spawn(...)`). |
| **`FE0504`** | Warning | `using` / `await using` resource passed into an unawaited `Task`/`ValueTask` returned from a non-`async` method, disposing the resource before the task completes (Rust lifetime `E0597`). |
| **`FE0505`** | Warning | Whole-compilation static lock-order inversion cycle (potential deadlock) across `lock`, `Mutex<T>`, `AsyncMutex<T>`, `RwLock<T>`, `AsyncRwLock<T>`, and `System.Threading.Lock`. |
| **`FE0506`** | Warning | Awaited async call drops an in-scope `CancellationToken` parameter when the callee accepts one. |
| **`FE0507`** | Warning | Unsafe `ValueTask`/`ValueTask<T>` double-`await`/reuse, field/property storage, or unguarded `.Result`/`.GetAwaiter().GetResult()` (undefined behavior / pool corruption). |
| **`FE0508`** | Warning | Infinite `while (true)` / `for (;;)` async loop that ignores an in-scope `CancellationToken`. |

---

## Structured Concurrency (`TaskScope`)

`TaskScope` (compiled with `.NET 11` `runtime-async=on` on `net11.0`) guarantees every spawned child task either completes or is cooperatively cancelled and drained before leaving an `await using` block—with fail-fast sibling cancellation and support for dynamically spawned grandchildren:

```csharp
using Ferrous.Concurrency;

await TaskScope.RunAsync(async scope =>
{
    Task<string> user = scope.Spawn(ct => FetchUserAsync(id, ct));
    Task<int> orders = scope.Spawn(ct => CountOrdersAsync(id, ct));
    await scope.WaitAllAsync();
    // Both tasks are guaranteed complete; if either faulted, the sibling was cancelled & drained.
});
```

---

## Pooled Reusable `IValueTaskSource` (`PooledValueTaskSource` & `ValueTaskSourcePool`)

For allocation-free async producer/consumer handoffs (channels, custom async locks, I/O completions, and pooled request pipelines), `Ferrous.Concurrency` provides bounded, version-token-checked `PooledValueTaskSource` and `PooledValueTaskSource<T>` backed by `ManualResetValueTaskSourceCore<T>`:

```csharp
using Ferrous.Concurrency;

// Use an isolated bounded pool (ideal for subsystems and deterministic simulation tests),
// or call PooledValueTaskSource.Rent<int>() for the default shared bounded pool.
var pool = new ValueTaskSourcePool<int>(maxCapacity: 64);

PooledValueTaskSource<int> source = pool.Rent();
short token = source.Token;
ValueTask<int> vt = source.AsValueTask(token);

// Producer must pass the rental token; stale tokens cannot corrupt a re-rented instance:
source.TrySetResult(token, 42);

// Awaiting consumes the result and automatically resets & returns the source to the pool (0 bytes/op):
int result = await vt;
```

An internal four-state handoff guarantees `ManualResetValueTaskSourceCore<T>.Reset()` never races with an in-flight `SetResult`/`SetException`, and stale double-awaits throw `InvalidOperationException` without double-returning the source to the pool.

---

## Lock-Free-Read Cache, Wait-Free SPSC Ring & Latest-Value Watch Channel

### `ConcurrentClockCache<TKey, TValue>`
Bounded, zero-allocation sharded CLOCK (second-chance) cache with **lock-free, seqlock-validated reads** (tear-free even for multi-word value structs, lazy referenced-bit writes) and backward-shift deletion (zero tombstones). Returns evicted entries by value via `Set(key, value, out evictedKey, out evictedValue)`.

### `SpscRingBuffer<T>` (`SpscProducer<T>` / `SpscConsumer<T>`)
Wait-free, bounded power-of-two single-producer / single-consumer ring buffer with 128-byte cache-line-padded cursors, cached peer indices, and zero-alloc single + batch `Span<T>` wraparound transfers:

```csharp
using Ferrous.Concurrency;

var (producer, consumer) = SpscRingBuffer.Create<long>(capacity: 1024);
producer.TryWrite(42L);
if (consumer.TryRead(out long item)) { /* ... */ }
```

### `WatchChannel` (`WatchSender<T>` / `WatchReceiver<T>`)
Rust `tokio::sync::watch`-style single-writer, multi-reader latest-value broadcast channel built on `PooledValueTaskSource<bool>` (0 bytes allocated on both fast-path and uncanceled async waits, O(1) cancellation unlink):

```csharp
using Ferrous.Concurrency;

var (tx, rx) = WatchChannel.Create(initialConfig);
tx.Send(updatedConfig); // coalesces intermediate updates; wakes all waiting receivers

while (await rx.WaitForChangeAsync(ct))
{
    Apply(rx.Borrow());
}
```

### Choosing the Right Channel / Queue

| Primitive | Topology | Semantics | Best For |
| :--- | :--- | :--- | :--- |
| **`SpscRingBuffer<T>`** | 1 producer, 1 consumer | Wait-free FIFO, non-blocking + batch `Span<T>` | Ultra-low-latency handoff between dedicated threads (audio, telemetry, I/O loops) |
| **`TypedChannel`** | MPSC / MPMC | Async FIFO queue (`SendAsync` / `ReceiveAllAsync`) | General async work queues and producer/consumer pipelines |
| **`WatchChannel`** | 1 producer, N consumers | Latest-value snapshot broadcast (coalesces updates) | Config reloads, health/leader state, shutdown signals |
