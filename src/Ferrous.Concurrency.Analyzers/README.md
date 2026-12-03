# Ferrous.Concurrency.Analyzers

Roslyn concurrency analyzers enforcing Rust-style thread safety (`FE0500`–`FE0508`):

| ID | Default | Description |
| :--- | :---: | :--- |
| **`FE0500`** | Warning | Thread-confined (`[ThreadConfined]` / `!Send`, transitive `!Send` fields, or thread-unsafe collection/`DbContext`) or unsynchronized mutable local captured across `Task.Run`, `TaskFactory.StartNew`, `Parallel.*`, `ThreadPool.QueueUserWorkItem`, `ChannelWriter.WriteAsync`/`TryWrite`, or `new Thread(...)`. |
| **`FE0501`** | Warning | Unsynchronized mutable `static` field or property (non-`readonly` `static` field, mutable `static` property, or `static readonly` mutable collection/array without `[ThreadStatic]`). |
| **`FE0502`** | Warning | Synchronous lock (`Monitor`, `ReaderWriterLockSlim`, `SpinLock`, `Mutex`, `System.Threading.Lock`, or a lease releasing one) held across an `await` point (`clippy::await_holding_lock`). Async gates like `SemaphoreSlim` and `AsyncMutex<T>` are allowed. |
| **`FE0503`** | Warning | Detached `Task.Run(...)` called when an active `TaskScope` is in scope (suggests `scope.Spawn(...)`). |
| **`FE0504`** | Warning | `using` / `await using` resource passed into an unawaited `Task`/`ValueTask` returned from a non-`async` method (Rust lifetime `E0597`). |
| **`FE0505`** | Warning | Whole-compilation static lock-order inversion cycle (potential deadlock) across `lock`, `Mutex<T>`, `AsyncMutex<T>`, `RwLock<T>`, `AsyncRwLock<T>`, and `System.Threading.Lock`. |
| **`FE0506`** | Warning | Awaited async call drops an in-scope `CancellationToken` parameter when the callee accepts one. |
| **`FE0507`** | Warning | Unsafe `ValueTask`/`ValueTask<T>` double-`await`, field/property storage, or unguarded `.Result`/`.GetAwaiter().GetResult()`. |
| **`FE0508`** | Warning | Infinite `while (true)` / `for (;;)` async loop that ignores an in-scope `CancellationToken`. |

See the [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
