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

---

## Generational Off-Heap Allocators (`NativeArena` & `NativeSlabPool`)

For hot paths that need bounded, GC-invisible memory (parsers, protocol buffers, per-request/per-frame scratch space, and fixed-size I/O or cache buffers) without sacrificing safety:

### `NativeArena` (`ArenaRef<T>`, `ArenaSlice` & `ArenaSpan<T>`)

A `[ThreadConfined]` fixed-capacity bump allocator backed by a single `NativeMemory.AlignedAlloc` block. Every allocation returns a generational handle (`ArenaRef<T>` for `where T : unmanaged`, `ArenaSlice` for byte ranges, or `ArenaSpan<T>` for typed unmanaged arrays with O(1) `.Slice(...)` and `.ElementAt(...)`); `Reset()` frees the entire block in O(1) and bumps `Generation` so stale handles fail fast instead of reading recycled memory:

```csharp
using Ferrous.Guard;

using var arena = new NativeArena(capacity: 64 * 1024, alignment: 64);
ArenaRef<long> counter = arena.Allocate(42L);
ArenaSlice payload = arena.AllocateBytes(128, alignment: 16, zeroMemory: true);
ArenaSpan<double> scores = arena.AllocateSpan<double>(16, zeroMemory: true);

arena.GetRef(counter) += 1;
arena.GetSpan(payload).Fill(0xAB);
arena.GetSpan(scores.Slice(4, 4)).Fill(1.5);

arena.Reset(); // O(1) free + bumps Generation; counter, payload & scores are now stale and rejected!
```

### `NativeSlabPool` (`SlabLease`, `IMemoryOwner<byte>` & `MemoryPool<byte>`)

A thread-safe, bounded pool of cache-line-aligned fixed-size native blocks with O(1) freelist rentals and **zero-pinning `Memory<byte>` / `IMemoryOwner<byte>` / `MemoryPool<byte>` interop**:

- **`SlabLease` (`Rent` / `TryRent`):** A `[MustUse]` `IDisposable` struct protected at compile time by `FE0205` (no by-value copies) and at runtime by per-slot generation tokens (stale copies are safe no-ops on `Dispose()` and throw `ObjectDisposedException` on `Span`/`Memory` access).
- **Zero-pinning `Memory<byte>` & `IMemoryOwner<byte>` (`SlabLease.Memory`, `RentMemory`, `TryRentMemory`, `AsMemoryPool`):** Because the slab already resides off-heap (`NativeMemory.AlignedAlloc`), `Memory<byte>.Pin()` never creates a GC `GCHandle`. Instead, each pin issues a pooled per-pin token (`ActivePins`) that quarantines the block from recycling or freeing until unpinned (and prevents copied `MemoryHandle` double-disposals or direct `MemoryManager<byte>.Unpin()` calls from stealing another active pin's count). Calling `pool.Dispose()` while leases or pins remain active rejects new rentals immediately and defers `NativeMemory.AlignedFree` until the final lease and pin finish.
- **Pooled `MemoryManager<byte>` contract:** Backing `MemoryManager<byte>` instances are pooled one per slot for 0-byte steady-state allocations (matching Kestrel's `PinnedBlockMemoryPool` and `ArrayPool<T>.Shared`). Do not retain or re-dispose extracted `Memory<byte>` values or pooled `IMemoryOwner<byte>` references after disposal.

```csharp
using System.Buffers;
using Ferrous.Guard;

using var pool = new NativeSlabPool(blockSize: 4096, blockCount: 64);

// Generation-guarded SlabLease with zero-pinning Memory<byte> for async I/O
using (SlabLease lease = pool.Rent(clearBlock: true))
{
    int bytesRead = await stream.ReadAsync(lease.Memory, cancellationToken);
    Process(lease.ReadOnlySpan[..bytesRead]);
}

// Direct IMemoryOwner<byte> / MemoryPool<byte> interop (e.g. System.IO.Pipelines)
using MemoryPool<byte> memoryPool = pool.AsMemoryPool(ownsPool: false);
using IMemoryOwner<byte> owner = memoryPool.Rent(4096);
using MemoryHandle pin = owner.Memory.Pin(); // zero GC GCHandle!
```

### `NativeSlabCache<TKey>` (`SlabCachePin`)

A thread-safe, bounded off-heap fixed-block CLOCK cache backed by a single `NativeMemory.AlignedAlloc` slab (zero GC objects for cached byte payloads) with ref-counted, zero-copy `[MustUse]`/`FE0205`-protected `SlabCachePin` read handles. Pinned blocks cannot be overwritten by concurrent CLOCK eviction or updates (pinned updates perform copy-on-write and detach the old block until its last reader unpins), and `Dispose()` defers `NativeMemory.AlignedFree` until all active pins finish:

```csharp
using Ferrous.Guard;

using var cache = new NativeSlabCache<long>(blockSize: 4096, blockCount: 256);
cache.Set(pageId, pageBytes);

if (cache.TryGet(pageId, out SlabCachePin pin))
{
    using (pin)
    {
        // Zero-copy, lock-free read of off-heap bytes—cannot be overwritten while pinned!
        ProcessPage(pin.Span);
    }
}
```

---

## Generational Handle Table (`SlotMap<T>`) & Exact Zero-Alloc LRU (`FixedLruCache<TKey, TValue>`)

- **`SlotMap<T>` (`SlotKey`)**: `[ThreadConfined]` flat-array generational handle table inspired by Rust's `slotmap`. O(1) `Insert`, `TryGet`, `GetRef`, `TryRemove`, and zero-alloc `foreach` enumeration. Every `SlotKey` carries `(MapId, Index, Generation)` so removed/cleared slots or keys from another `SlotMap<T>` fail safely instead of aliasing newly inserted entries.
- **`FixedLruCache<TKey, TValue>`**: `[ThreadConfined]` flat-array exact O(1) LRU cache with zero allocations after construction. `Set(key, value, out evictedKey, out evictedValue)` returns evicted entries by value with zero closure allocations.

### When to Use Which Zero-Alloc Primitive

| Primitive | Thread Safety | Memory | Best For |
| :--- | :--- | :--- | :--- |
| **`NativeArena`** | `[ThreadConfined]` | Off-heap (`NativeMemory`) | Variable-sized `unmanaged` / byte scratch data freed **all at once** (`Reset()`)—parsers, protocol buffers, per-request graphs |
| **`NativeSlabPool`** | Thread-safe | Off-heap (`NativeMemory`) | Fixed-size raw byte blocks rented and returned **independently** under a hard memory cap |
| **`NativeSlabCache<TKey>`** | Thread-safe | Off-heap (`NativeMemory`) | Fixed-size cached **byte payloads** (pages, frames, serialized buffers) needing zero GC tracking & zero-copy pinned reads |
| **`SlotMap<T>`** | `[ThreadConfined]` | Flat managed array | O(1) insert/lookup/delete of **typed values** with ABA-proof generational `SlotKey` handles (connection/session/entity tables) |
| **`FixedLruCache<K, V>`** | `[ThreadConfined]` | Flat managed array | **Exact O(1) LRU** eviction with 0 steady-state allocations (single writer or wrapped in `Mutex<T>`) |
| **`ConcurrentClockCache<K, V>`** (`Ferrous.Concurrency`) | Thread-safe (lock-free reads) | Sharded flat arrays | High-throughput **concurrent** key/value caching with lock-free tear-free reads & CLOCK eviction |
| **`FusionCache` / `HybridCache`** | Thread-safe | Managed heap | TTL/sliding expiration, stampede protection, fail-safe, distributed L2 caching |
