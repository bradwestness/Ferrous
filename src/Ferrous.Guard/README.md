# Ferrous.Guard

Zero-allocation, stack-allocated RAII scope guards (`ref struct`) for .NET—bringing Rust's `Drop` / `defer` pattern to C# without heap allocations or boxing.

## Installation

```bash
dotnet add package Ferrous.Guard
```

## Quick Example

```csharp
using Ferrous.Guard;

// Zero-allocation state passing (no closure allocation)
using var guard = ScopeGuard.Defer(resource, static r => r.Release());

// Commit / rollback pattern
using var rollback = ScopeGuard.Defer(transaction, static tx => tx.Rollback());
transaction.Commit();
rollback.Dismiss();

// RAII pooled buffer (exact-length .Span, auto-clears references, no double-return)
using var rented = RentedBuffer.Rent<byte>(4096);
ReadPayload(rented.Span);

// SmallVec-style stack-first growable buffer spilling to ArrayPool only if needed
using var items = new SmallBuffer<int>(stackalloc int[16]);
items.Add(1);
items.AddRange([2, 3, 4]);
Process(items.WrittenReadOnlySpan);

// Delegate-free RAII state restoration via C# ref fields & std::mem helpers
using var tempFlag = ScopedValue.Set(ref _inBatch, true);
IDisposable? owned = Mem.Take(ref _handle);

// Fixed-capacity stack list and FIFO ring buffer
var fixedList = new FixedList<int>(stackalloc int[8]);
var ring = new FixedRingBuffer<int>(stackalloc int[8]);

// Generational off-heap bump arena & bounded native slab pool (zero GC scan)
using var arena = new NativeArena(capacity: 64 * 1024);
ArenaRef<long> entry = arena.Allocate(42L);
ArenaSpan<int> batch = arena.AllocateSpan<int>(32, zeroMemory: true);
arena.Reset(); // O(1) free + generation bump invalidating stale handles

using var slabPool = new NativeSlabPool(blockSize: 4096, blockCount: 16);
using SlabLease lease = slabPool.Rent(clearBlock: true);
using IMemoryOwner<byte> owner = slabPool.RentMemory(); // zero-pinning Memory<byte> / MemoryPool<byte> interop

// Off-heap ref-counted CLOCK block cache (zero GC payload objects, zero-copy pinned reads)
using var slabCache = new NativeSlabCache<long>(blockSize: 4096, blockCount: 64);
slabCache.Set(1L, payloadBytes);
if (slabCache.TryGet(1L, out SlabCachePin pin)) { using (pin) { Consume(pin.Span); } }

// Generational SlotMap<T> & exact O(1) FixedLruCache<TKey, TValue> (0 steady-state allocs)
var slots = new SlotMap<string>(initialCapacity: 64);
SlotKey key = slots.Insert("session-1");
var lru = new FixedLruCache<int, string>(capacity: 64);
```

See the [Scope Guards Guide](https://github.com/bradwestness/Ferrous/wiki/Scope-Guards) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
