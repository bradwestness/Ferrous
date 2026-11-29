# Scope Guards (`Ferrous.Guard`)

`ScopeGuard` and `ScopeGuard<TState>` are stack-allocated `ref struct` types that run cleanup logic immediately when leaving a `using` scope—even if an exception unwinds the stack.

## Basic Usage

```csharp
using Ferrous.Guard;

using var guard = ScopeGuard.Defer(() => Console.WriteLine("Leaving scope"));
```

## Zero-Allocation State Passing

To avoid closure allocations when capturing local variables, pass explicit state and a `static` lambda:

```csharp
using var guard = ScopeGuard.Defer(handle, static h => h.Release());
```

## Commit / Rollback with `Dismiss()`

Disarm a guard once a multi-step operation succeeds:

```csharp
using var rollback = ScopeGuard.Defer(transaction, static tx => tx.Rollback());

PerformWork(transaction);
transaction.Commit();
rollback.Dismiss();
```
