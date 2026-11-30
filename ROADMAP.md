# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.7.0` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (High-Signal Safety, Quick-Fix Parity & Production Hardening)

- **`ValueTask`, Native Memory & Unmanaged Handle Safety (Frontier B):**
  - **`ValueTask` UB Detection:** Flag double-`await`ing a `ValueTask`/`ValueTask<T>`, storing a `ValueTask` in a field, or calling `.Result`/`.GetAwaiter().GetResult()` before completion (pool corruption / undefined behavior, analogous to polling a completed Rust `Future`).
  - **Unmanaged Memory & Handle Lifecycles:** CFG-based leak, use-after-free, and double-free checks for `NativeMemory.Alloc`/`Free`, `Marshal.AllocHGlobal`/`FreeHGlobal`, and `GCHandle.Alloc`/`Free`.
  - **Uncancellable Async Loops:** Flag `while (true)` async loops with no `CancellationToken` check when a token is in scope.
- **IDE Quick-Fix Parity for v2.5–v2.7 Rules (Frontier D):**
  - Add 1-click `Ctrl+.` fixes for `FE0429` (`Enum.IsDefined` guard), `FE0433` (`readonly`/`init`), `FE0437` (`readonly record struct`), `FE0439` (`buf.AsSpan(0, len)`), `FE0441` (`in`/`ref` parameter), `FE0504` (`async`/`await`), and `FE0506` (forward `CancellationToken`).
- **Real-World Precision, IDE Latency & Coverage Audit (Frontier E):**
  - Stress-test all 58+ analyzers against `FerrousMusicStore` and real-world .NET codebases to eliminate edge-case false positives.
  - Benchmark Roslyn analyzer execution time and memory footprint so IDE typing latency stays crisp as the rule suite grows.
  - Maintain ≥ 90% line coverage across every analyzer and code-fix package with exact-span (`CompileAssert.VerifySpans`) and round-trip compile tests.

## Next (Cross-Method Analysis, Compile-Time Format/AOT/Time & Derive Generators)

- **Cross-Method Interprocedural Flow Analysis (Frontier A):**
  - Extend `FE0502` (lock-across-`await`) and `FE0505` (lock-order deadlock cycles) across same-compilation helper calls.
  - Track cross-method `ArrayPool<T>` / `IDisposable` ownership handoff and `[Immutable]` / `[Borrow]` enforcement into unannotated same-compilation callees.
- **Compile-Time Format, Time & NativeAOT Safety (Frontier C):**
  - `string.Format` / `ILogger` placeholder-argument arity and hole checks (Rust `format!`).
  - Culture-dependent `Parse`/`ToString` checks on numeric/date types without `CultureInfo.InvariantCulture`.
  - Typed time discipline (`DateTime.Now` vs. `TimeProvider` / `DateTimeOffset.UtcNow`, inspired by Rust's `chrono`/`jiff`).
  - Flag reflection-based `JsonSerializer.Serialize`/`Deserialize` calls lacking `JsonTypeInfo<T>` in NativeAOT projects (Rust `serde`).
- **Rust-Style Derive Generators (Frontier D):**
  - `[TypedBuilder]` source generator for compile-time typestate builders (like Rust's `bon` / `typed-builder`).
  - Zero-allocation `TryFrom` enum generator returning `Result<TEnum, TUnderlying>` as an idiomatic companion to `FE0429`.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes`, and `dotnet fe` based on real-world production usage and community requests.

## Later (Hard Language / CLR Wall — Tracking Future C# & Runtime Evolution)

These four Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators, LINQ `SelectMany`, and `FE0401` early-return quick-fixes bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` requires C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, and `FE0439` deliver Rust-grade RAII for handles, locks, pools, and transactions, while general heap memory remains managed by the .NET tracing GC.
