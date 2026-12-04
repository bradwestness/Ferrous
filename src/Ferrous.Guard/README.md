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
arena.Reset(); // O(1) free + generation bump invalidating stale handles

using var slabPool = new NativeSlabPool(blockSize: 4096, blockCount: 16);
using SlabLease lease = slabPool.Rent(clearBlock: true);
```

See the [Scope Guards Guide](https://github.com/bradwestness/Ferrous/wiki/Scope-Guards) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
