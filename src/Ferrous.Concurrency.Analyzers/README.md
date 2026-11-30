# Ferrous.Concurrency.Analyzers

Roslyn concurrency analyzers enforcing Rust-style thread safety (`FE0500`–`FE0501`):

| ID | Default | Description |
| :--- | :---: | :--- |
| **`FE0500`** | Warning | Thread-confined (`[ThreadConfined]` / `!Send` or thread-unsafe collection/DbContext) value captured across `Task.Run`, `Parallel.*`, `ThreadPool.QueueUserWorkItem`, or `new Thread(...)`. |
| **`FE0501`** | Warning | Unsynchronized mutable static field (non-`readonly` `static` field or `static readonly` mutable collection/array without `[ThreadStatic]`). |

See the [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
