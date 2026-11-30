# Concurrency & Analyzers (`Ferrous.Concurrency` + `Ferrous.Concurrency.Analyzers`)

Rust-inspired data-owning mutual exclusion and compile-time thread-safety checks for .NET.

## Data-Owning Mutexes (`Ferrous.Concurrency`)

- **`Mutex<T>`** wraps `System.Threading.Lock` and owns the protected value. Access is only possible via a stack-allocated `ref struct MutexGuard<T>` returned by `Lock()` or `TryLock(out var guard)`—which C# guarantees cannot escape to the heap or be held across `await`.
- **`AsyncMutex<T>`** provides `ValueTask<AsyncMutexGuard<T>> LockAsync(CancellationToken)` with a zero-allocation uncontended fast path and `.NET 11` runtime async (`runtime-async=on`) support on `net11.0`.

```csharp
using Ferrous.Concurrency;

var counter = new Mutex<int>(0);
using (var guard = counter.Lock())
{
    guard.Value++;
}
```

## Static Analyzers (`Ferrous.Concurrency.Analyzers`)

| ID | Default | Description |
| :--- | :---: | :--- |
| **`FE0500`** | Warning | Thread-confined (`[ThreadConfined]` / `!Send`, or thread-unsafe collections like `List<T>`, `Dictionary<K, V>`, `DbContext`) captured across `Task.Run`, `Parallel.*`, `ThreadPool.QueueUserWorkItem`, or `new Thread(...)`. |
| **`FE0501`** | Warning | Unsynchronized mutable `static` field (non-`readonly` `static` fields or `static readonly` mutable collections/arrays without `[ThreadStatic]`). |
