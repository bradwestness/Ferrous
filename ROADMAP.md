# Ferrous Roadmap

## Phase 1: Core Utilities (The Foundation)

Zero-allocation runtime structures that bring Rust's RAII and functional error-handling patterns to .NET.

- [x] **`Ferrous.Core`** — Shared attribute contracts (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`) so runtime types can opt into Phase 2/3 analyzers immediately.
- [x] **`Ferrous.Guard`** — Stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`) with pattern-based `Dispose()` for GC-free `using var` and `.Dismiss()` support.
- [x] **`Ferrous.Results`** — Allocation-free `readonly struct` `Result<T, E>` and `Option<T>` with explicit uninitialized-`default` protection, rich combinators (`Map`, `MapErr`, `AndThen`, `OrElse`, `Match`, `TryGet*`), and `.NET 11` native union light-up.
- [x] **`Ferrous`** — Top-level NuGet metapackage referencing all `Ferrous.*` packages with transitive analyzer asset flow.

## Phase 2: Expressive Syntax (Source Generators & Validation)

Compile-time code generation and Roslyn diagnostics.

- [ ] **`Ferrous.Unions`** (`IIncrementalGenerator`, `netstandard2.0`)
  - Attribute-driven `[DiscriminatedUnion]` generator for Rust-style tagged unions with inline named variants (including duplicate payload types).
  - **`.NET 10` polyfill → `.NET 11` light-up:** Generates zero-boxing `readonly struct` unions with `.Match()`, `Equals`, `GetHashCode`, and `TryGet*` on `.NET 10`, and automatically emits C# 15's custom `[Union]` protocol (`HasValue` / `TryGetValue`) on `.NET 11+` (or when `<LangVersion>15</LangVersion>` is enabled) for native exhaustive `switch` expressions with zero boxing.
- [ ] **`Ferrous.Annotations`** (`DiagnosticAnalyzer`, `netstandard2.0`)
  - Enforces `[MustUse]` on methods, constructors, and types (including `Result<T, E>`, `Option<T>`, and `ScopeGuard`).
  - Unwraps `Task<T>` / `ValueTask<T>` so `await`ing a `[MustUse]` return value without consuming it still triggers a diagnostic.
  - Respects explicit discard (`_ = ...`) as an intentional opt-out.

## Phase 3: The "Borrow Checker" (Advanced Static Analysis)

Flow-sensitive static analysis replicating Rust's affine ownership and typestate guarantees.

- [ ] **`Ferrous.Ownership`** (`DiagnosticAnalyzer`, `netstandard2.0`)
  - Forward data-flow analysis over Roslyn's `IOperation` + `ControlFlowGraph` (`ControlFlowGraph.Create`).
  - Tracks local variable liveness across branches (`if`/`else`, `switch`), loops, `try`/`catch`/`finally`, and lambdas/closures.
  - Passing a local to a `[Consuming]` parameter marks the symbol moved; any subsequent read/mutation emits a compile-time error.
- [ ] **`Ferrous.States`** (Typestate Protocol)
  - Pairs with `Ferrous.Ownership` via `[ConsumesSelf]` on state-transition methods (e.g., `Published Publish()` on `Draft`), invalidating the receiver variable after transition.
  - Prevents direct construction or reuse of stale state instances.
