# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and self-explaining `rustc`-style diagnostics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`). Built for strict `TreatWarningsAsErrors` CLI and **agentic coding loops**, where the compiler catches bugs and tells the author (human or AI) exactly how to fix them in one pass.

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.7.0` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (High-Signal Compiler Guardrails for Strict `dotnet build` & Agentic Loops)

- **`ValueTask`, Native Memory & Unmanaged Handle Safety:**
  - **`ValueTask` UB Detection:** Flag double-`await`ing a `ValueTask`/`ValueTask<T>`, storing a `ValueTask` in a field, or calling `.Result`/`.GetAwaiter().GetResult()` before completion (pool corruption / undefined behavior, analogous to polling a completed Rust `Future`).
  - **Unmanaged Memory & Handle Lifecycles:** CFG-based leak, use-after-free, and double-free checks for `NativeMemory.Alloc`/`Free`, `Marshal.AllocHGlobal`/`FreeHGlobal`, and `GCHandle.Alloc`/`Free`.
  - **Uncancellable Async Loops:** Flag `while (true)` async loops with no `CancellationToken` check when a token is in scope.
- **Agentic Guardrails & Anti-Suppression Enforcement (`dotnet fe audit`):**
  - Flag unjustified `#pragma warning disable FE*` and `[SuppressMessage(..., "FE*")]` lacking a real justification in `dotnet fe audit` so automated coding loops cannot silently disable safety rules to force a green build.
  - Machine-readable JSON / SARIF output in `dotnet fe` for CI gates and agent toolchains.
- **Real-World Precision, Build Speed & Coverage Hardening:**
  - Stress-test all 58+ analyzers against `FerrousMusicStore` and real-world .NET codebases to eliminate false positives (which derail agentic loops).
  - Benchmark `dotnet build` analyzer overhead so strict compilation stays fast.
  - Maintain ≥ 90% line coverage across every analyzer package with exact-span (`CompileAssert.VerifySpans`) tests.

## Next (Cross-Method Analysis, Compile-Time Format/AOT/Time & Derive Generators)

- **Cross-Method Interprocedural Flow Analysis:**
  - Extend `FE0502` (lock-across-`await`) and `FE0505` (lock-order deadlock cycles) across same-compilation helper calls.
  - Track cross-method `ArrayPool<T>` / `IDisposable` ownership handoff and `[Immutable]` / `[Borrow]` enforcement into unannotated same-compilation callees.
- **Compile-Time Format, Time & NativeAOT Safety:**
  - `string.Format` / `ILogger` placeholder-argument arity and hole checks (Rust `format!`).
  - Culture-dependent `Parse`/`ToString` checks on numeric/date types without `CultureInfo.InvariantCulture`.
  - Typed time discipline (`DateTime.Now` vs. `TimeProvider` / `DateTimeOffset.UtcNow`, inspired by Rust's `chrono`/`jiff`).
  - Flag reflection-based `JsonSerializer.Serialize`/`Deserialize` calls lacking `JsonTypeInfo<T>` in NativeAOT projects (Rust `serde`).
- **Rust-Style Derive Generators:**
  - `[TypedBuilder]` source generator for compile-time typestate builders (like Rust's `bon` / `typed-builder`).
  - Zero-allocation `TryFrom` enum generator returning `Result<TEnum, TUnderlying>` as an idiomatic companion to `FE0429`.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback (including IDE Quick-Fixes):**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes` (e.g., quick-fixes for v2.5–v2.7 rules), and `dotnet fe` based on real-world production usage and community requests.

## Later (Hard Language / CLR Wall — Tracking Future C# & Runtime Evolution)

These four Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators and LINQ `SelectMany` bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` requires C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, and `FE0439` deliver Rust-grade RAII for handles, locks, pools, and transactions, while general heap memory remains managed by the .NET tracing GC.
