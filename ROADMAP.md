# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and self-explaining `rustc`-style diagnostics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`). Built for strict `TreatWarningsAsErrors` CLI and **agentic coding loops**, where the compiler catches bugs and tells the author (human or AI) exactly how to fix them in one pass.

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v3.5.0` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (Zero-Alloc Hardening, CLI-First Adoption & Precision)

- **Wider `[NoAlloc]` Coverage & Full Call-Chain Diagnostics (`Ferrous.Pedantic` `FE0413`, `FE0421`, `FE0422`):**
  - Expand `FE0413` and `FE0422` to flag hidden heap allocations inside `[NoAlloc]` scopes: string interpolation (when not lowered to an `[InterpolatedStringHandler]`), string `+` concatenation, `params` array allocations (exempting C# 13 `params ReadOnlySpan<T>`), LINQ (`Enumerable.*`), interface `foreach` (boxing struct enumerators / allocating class enumerators), `yield` iterators, non-cached delegate allocations, high-confidence allocating BCL methods (`ToArray`, `ToList`, `string.Split`/`Format`/`Join`, `Task.FromResult`), and `async Task`/`Task<T>` (permitting `async ValueTask` with `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]`).
  - Upgrade `InterproceduralContractAnalyzer` (`FE0421` and `FE0422`) to report the full transitive call chain (e.g., `Commit() -> Append() -> FormatKey()`) and attach the leaf throw/allocation location in `additionalLocations`.
- **Async & GC-Budget Assertions (`Ferrous.Testing` `AllocAssert`):**
  - Extend `AllocAssert` with `ZeroAsync` / `AtMostAsync`, `PerOperation` / `PerOperationAsync` (measuring across thread hops via `GC.GetTotalAllocatedBytes(precise: true)` after warmup), and `NoGc` / `NoGcAsync` (`GC.CollectionCount` gen0/1/2 regression guards).
- **Hardened Zero-Alloc Runtime Primitives (`Ferrous.Concurrency` & `Ferrous.Guard`):**
  - **`PooledValueTaskSource` / `PooledValueTaskSource<T>` (`Ferrous.Concurrency`):** Bounded, reusable `IValueTaskSource` built on `ManualResetValueTaskSourceCore<T>` with version-token validation and Faultline `ExploreSchedules` + `SweepCancellation` verification.
  - **Generational Off-Heap Allocators (`Ferrous.Guard`):** `NativeArena` (bump allocator over `NativeMemory.AlignedAlloc` with `Reset()` / `Dispose()` and generation-checked `ArenaRef<T>` / `ArenaSlice` handles for `where T : unmanaged`, zero GC scan) and `NativeSlabPool` (fixed-size bounded native block pool with `[MustUse]` / `FE0205`-protected leases and encapsulated `// SAFETY:` invariants).
- **`dotnet fe check` Triage & Incremental Adoption:**
  - Add `--summary` (grouped diagnostic counts by `FE*` rule and project from merged SARIF runs) and `--baseline <sarif>` (fail CI only on *new* diagnostics compared to a checked-in baseline) so legacy multi-project repos can adopt `dotnet fe check --pedantic` incrementally without fixing hundreds of pre-existing warnings up front.
  - Add `--rules <prefix|id,...>` filtering and optional `--format json` output for automated agentic/CI pipelines.
- **Ongoing External OSS Analyzer Sweeps:**
  - Expand the [16-repo Zero-Touch OSS Analyzer Sweep](docs/OSS-Analyzer-Sweep.md) (Polly, Markdig, Garnet, Npgsql, Orleans, Quartz.NET, Akka.NET, MassTransit, YARP, EF Core, Kestrel, gRPC, RabbitMQ, LiteDB, Azure Cosmos DB .NET SDK, FusionCache) using `dotnet fe check --warn-only --sarif`, turning every edge case into exact-span regression tests.
- **Real-World Precision, DST & Coverage Hardening:**
  - Expand [`tests/Ferrous.Simulation.Tests`](tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj) with additional Faultline deterministic simulation scenarios (e.g., `Ferrous.AspNetCore` over `Faultline.AspNetCore` Kestrel virtual transport, async railway combinators under cancellation storms, and higher-seed nightly fuzzing via `dotnet fl fuzz`).
  - Stress-test the analyzer suite and runtime primitives against `FerrousMusicStore`, `samples/Ferrous.OrderBook`, and external production .NET codebases to eliminate edge-case false positives in agentic coding loops.
  - Maintain ≥ 90% line coverage across every package with exact-span (`CompileAssert.VerifySpans`) tests.

## Next (External Ecosystem & Future C# / .NET Evolution)

- **Zero-Config GitHub Action & Code Scanning Integration:**
  - Publish a reusable GitHub Action wrapping `dotnet fe check --pedantic --sarif` with automatic upload to GitHub Code Scanning (PR inline annotations with zero `.csproj` changes).
- **Plain-C# Quick-Fixes in `Ferrous.CodeFixes` (Boosting `Ferrous.Analyzers`):**
  - Add one-click IDE code fixes for high-frequency plain-C# rules (`FE0429` unchecked enum cast, `FE0434` undisposed field, `FE0444` culture-dependent formatting, `FE0445` ambient clock access, `FE0506` `CancellationToken` propagation, `FE0507` `ValueTask` misuse) so `Ferrous.Analyzers` users get automated fixes without requiring runtime types.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes`, and `dotnet fe` based on real-world production usage and community requests.

## Later (Hard Language / CLR Wall — Tracking Future C# & Runtime Evolution)

These four Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators and LINQ `SelectMany` bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` requires C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, and `FE0439` deliver Rust-grade RAII for handles, locks, pools, and transactions, while general heap memory remains managed by the .NET tracing GC.
