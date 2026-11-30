# Ferrous.Concurrency

Rust-inspired data-owning mutual exclusion primitives for .NET (`net10.0;net11.0`, compiled with `.NET 11` `runtime-async=on`):

- **`Mutex<T>`** (backed by `System.Threading.Lock`) + stack-allocated `ref struct MutexGuard<T>` so protected state can only be accessed while holding the lock and can never escape across `await`.
- **`AsyncMutex<T>`** (`ValueTask`-based async mutex with zero-allocation uncontended fast path) + `AsyncMutexGuard<T>`.

```csharp
using Ferrous.Concurrency;

var counter = new Mutex<int>(0);
using (var guard = counter.Lock())
{
    guard.Value++;
}
```

See the [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
