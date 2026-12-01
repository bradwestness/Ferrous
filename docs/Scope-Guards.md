# Scope Guards (`Ferrous.Guard`)

> **What is a Scope Guard (RAII)?** *RAII* ties cleanup to lexical scope exit—just like C#'s `using var`, except `ScopeGuard.Defer(...)` lets you run **any** ad-hoc cleanup or rollback action (returning an `ArrayPool<T>` buffer, deleting a temp file, rolling back a transaction) when leaving the block, with zero heap allocation. *(New to Rust terminology? See [[Rust Concepts for C# Developers|Concepts-Glossary]].)*

`ScopeGuard` and `ScopeGuard<TState>` are stack-allocated `ref struct` types that run cleanup logic immediately when leaving a `using` scope—even on early `return` or exceptions—with **zero heap allocations**.

---

## Example: Staging Files & Returning Pooled Buffers

In vanilla .NET, ad-hoc cleanup for resources that don't implement `IDisposable` (temp files, `ArrayPool<T>` buffers, feature-flag overrides, or transaction rollbacks) usually means nested `try`/`finally` blocks with manual `bool committed` flags, or allocating a throwaway `IDisposable` wrapper class:

```csharp
// Vanilla C#: nested try/finally + manual boolean bookkeeping
byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
bool committed = false;
string tempFile = Path.GetTempFileName();
try
{
    WritePayload(tempFile, buffer);
    await UploadAsync(tempFile);
    File.Move(tempFile, finalPath, overwrite: true);
    committed = true;
}
finally
{
    ArrayPool<byte>.Shared.Return(buffer);
    if (!committed && File.Exists(tempFile))
    {
        File.Delete(tempFile);
    }
}
```

With `Ferrous.Guard`, cleanup stays right next to acquisition, runs in reverse (LIFO) order on every exit path, and `Dismiss()` disarms rollback cleanly once the operation succeeds:

```csharp
using System.Buffers;
using Ferrous.Guard;

byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
using var returnBuf = ScopeGuard.Defer(buffer, static b => ArrayPool<byte>.Shared.Return(b));

string tempFile = Path.GetTempFileName();
using var deleteTemp = ScopeGuard.Defer(tempFile, static path =>
{
    if (File.Exists(path))
    {
        File.Delete(path);
    }
});

WritePayload(tempFile, buffer);
File.Move(tempFile, finalPath, overwrite: true);
deleteTemp.Dismiss(); // Commit succeeded; keep the moved file, still return buffer!
```

> **Note:** Because `ScopeGuard` is a `ref struct`, it cannot be held across `await` (for async methods, place synchronous critical sections in a helper or use a `try`/`finally` around the `await`).

---

## Benefits Over Vanilla .NET

| Concern | Vanilla .NET (`try`/`finally` or `IDisposable` wrapper) | `ScopeGuard` / `ScopeGuard<TState>` |
| :--- | :--- | :--- |
| **Heap allocations** | Custom `IDisposable` class allocates on every call; capturing lambdas allocate closures | **0 bytes** on the heap when using `ScopeGuard.Defer(state, static s => ...)` |
| **Locality** | Cleanup is pushed to the bottom of the method | Cleanup is declared on the line immediately after acquisition |
| **Forgotten `using`** | Easy to forget to dispose a helper | `[MustUse]` triggers `FE0001` at compile time if you forget `using var` |
| **Accidental closure alloc** | Silent heap allocation | `FE0403` (`Ferrous.Pedantic`) warns if a capturing lambda is passed to `ScopeGuard.Defer(Action)` |
| **Commit / rollback** | Manual `bool succeeded` flags | Built-in `guard.Dismiss()` |

---

## RAII Pooled Buffers (`RentedBuffer<T>` & `SmallBuffer<T>`)

`Ferrous.Guard` also provides zero-allocation RAII buffers over `ArrayPool<T>`—eliminating forgotten `Return`, wrong `clearArray` flags, double-returns, and unsliced oversized arrays:

```csharp
using Ferrous.Guard;

// Exact-length pooled buffer: Span.Length == 1024 even if ArrayPool rents 2048.
// Reference types are cleared automatically on Dispose(); double-Dispose is a safe no-op.
using var buffer = RentedBuffer.Rent<byte>(1024);
FillHeader(buffer.Span);

// SmallVec-style stack-first buffer: 0 heap allocations unless count exceeds stackalloc capacity.
using var scratch = new SmallBuffer<int>(stackalloc int[16]);
scratch.Add(10);
scratch.AddRange([20, 30, 40]);
Consume(scratch.WrittenReadOnlySpan);
```

---

## Delegate-Free `ScopedValue<T>`, `Mem`, & Fixed-Capacity Stack Collections

- **`ScopedValue.Set(ref field, tempValue)`**: uses C# `ref` fields to restore `field` on scope exit with zero delegate/closure overhead (supports `Dismiss()`).
- **`Mem.Take(ref field)` / `Mem.Replace(ref field, next)` / `Mem.Swap(ref a, ref b)`**: zero-allocation Rust `std::mem` ownership-transfer helpers.
- **`FixedList<T>` & `FixedRingBuffer<T>`**: `Span<T>`-backed fixed-capacity list (`TryPush`, `TryPushRange`, `TryPop`) and FIFO ring buffer (`TryEnqueue`, `EnqueueOverwrite`, `TryDequeue`, `CopyTo`).
