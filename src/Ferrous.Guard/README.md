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
```

See the [Scope Guards Guide](https://github.com/bradwestness/Ferrous/wiki/Scope-Guards) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
