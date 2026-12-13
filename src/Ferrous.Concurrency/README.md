# Ferrous.Concurrency

Rust-inspired data-owning mutual exclusion primitives for .NET (`net10.0;net11.0`, compiled with `.NET 11` `runtime-async=on`):

- **`Mutex<T>`** (backed by `System.Threading.Lock`) + stack-allocated `ref struct MutexGuard<T>` so protected state can only be accessed while holding the lock and can never escape across `await`.
- **`AsyncMutex<T>`** & **`AsyncRwLock<T>`** (`ValueTask`-based async locks with zero-allocation uncontended fast paths, bounded pooled `IValueTaskSource` waiters for zero-allocation contended steady state, and acquisition-token-guarded release).
- **`TaskScope`**, **`TypedChannel`**, **`WatchChannel`** (`tokio::sync::watch` latest-value broadcast), **`OnceLock<T>`**, and **`PooledValueTaskSource` / `PooledValueTaskSource<T>`** (bounded, version-token-checked reusable `IValueTaskSource` with zero-allocation steady state).
- **`ConcurrentClockCache<TKey, TValue>`** (sharded zero-alloc CLOCK cache with lock-free seqlock reads) and **`SpscRingBuffer<T>`** (wait-free cache-line-padded SPSC ring buffer with batch `Span<T>` transfers).

```csharp
using Ferrous.Concurrency;

var counter = new Mutex<int>(0);
using (var guard = counter.Lock())
{
    guard.Value++;
}
```

See the [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
