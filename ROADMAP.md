# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and self-explaining `rustc`-style diagnostics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`). Built for strict `TreatWarningsAsErrors` CLI and **agentic coding loops**, where the compiler catches bugs and tells the author (human or AI) exactly how to fix them in one pass.

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v3.3.1` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (Real-World Precision & Coverage Hardening)

- **Zero-Touch External OSS Analyzer Sweep:**
  - Run the Ferrous analyzer suite (`<FerrousPedantic>true</FerrousPedantic>`, `FE04xx`, `FE05xx`) via zero-touch MSBuild analyzer injection (`CustomAfterMicrosoftCommonTargets` + SARIF output) against high-profile, concurrency- and memory-heavy .NET repositories (e.g., Garnet, Kestrel, Orleans, Polly) to mine real-world false positives and turn every edge case into exact-span regression tests.
- **Real-World Precision & Coverage Hardening:**
  - Stress-test the analyzer suite and runtime primitives against `FerrousMusicStore`, `samples/Ferrous.OrderBook`, and external production .NET codebases to eliminate edge-case false positives in agentic coding loops.
  - Maintain ≥ 90% line coverage across every package with exact-span (`CompileAssert.VerifySpans`) tests.

## Next (External Ecosystem & Future C# / .NET Evolution)

- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes` (e.g., quick-fixes for v2.6–v3.0 rules), and `dotnet fe` based on real-world production usage and community requests.

## Later (Hard Language / CLR Wall — Tracking Future C# & Runtime Evolution)

These four Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators and LINQ `SelectMany` bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` requires C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, and `FE0439` deliver Rust-grade RAII for handles, locks, pools, and transactions, while general heap memory remains managed by the .NET tracing GC.
