# Ferrous Roadmap

`Ferrous` `1.0.0` completes the initial 3-phase vision: zero-allocation RAII guards (`Ferrous.Guard`), `Result<T, TError>` / `Option<T>` (`Ferrous.Results`), zero-boxing discriminated unions with `.NET 11` C# 15 `[Union]` light-up (`Ferrous.Unions`), `[MustUse]` enforcement (`Ferrous.Annotations`), CFG-based affine move semantics (`Ferrous.Ownership`), and linear typestate verification (`Ferrous.States`), all bundled under the `Ferrous` metapackage.

---

## Now (1.0.x — Polish & IDE Ergonomics)

- [x] **Roslyn CodeFixProviders:**
  - Quick-fix for `FE0001` (`[MustUse]`) to insert an explicit `_ = ...` discard (`MustUseCodeFixProvider`).
  - Quick-fix for `FE0301` (`[Typestate]` transition missing `[ConsumesSelf]`) to add `[ConsumesSelf]` automatically (`TypestateCodeFixProvider`).
- [x] **BenchmarkDotNet Suite (`benchmarks/Ferrous.Benchmarks`):**
  - Allocation and throughput baselines verifying zero-allocation guarantees for `ScopeGuard<TState>`, `Result<T, TError>`, and generated `[DiscriminatedUnion]` structs vs exceptions and boxed objects.
- [x] **Transitive Metapackage Smoke Test:**
  - CI integration test consuming the packed `Ferrous` `.nupkg` from a local feed to guarantee all source generators and analyzers activate transitively for downstream users.

## Next (1.1 – 1.2 — Deeper Ergonomics, CLI Tooling & Interop)

- **`Ferrous.Tool` (`dotnet fe` .NET CLI Tool):**
  - `dotnet fe expand [TypeName]` — `cargo expand`-style terminal viewer for Roslyn source-generated `.g.cs` output (`[DiscriminatedUnion]` and other generators) without manual `EmitCompilerGeneratedFiles` hunting.
  - `dotnet fe graph` — scans a solution for `[Typestate]` / `[ConsumesSelf]` state machines, emits Mermaid `stateDiagram-v2` (or ASCII/DOT) graphs, and flags unreachable or dead-end states across assemblies.
  - `dotnet fe init [--strict]` — one-command onboarding that installs `Ferrous` and configures `.editorconfig` severities for `FE*` diagnostics (`--strict` elevates warnings to errors).
  - `dotnet fe audit` — Cargo-style single-command health check combining `FE*` diagnostics, `Nullable` / `TreatWarningsAsErrors` hygiene, vulnerable NuGet package checks, and optional license allowlists.
- **Clippy-Style Pedantic Analyzer Suite (`Ferrous.Pedantic` / `FE0400`–`FE0404`):**
  - `FE0400` (`exhaustive_enums`): Compile-time exhaustiveness checking on C# `enum` `switch` expressions/statements (including optional `[Exhaustive]` enums).
  - `FE0401` (`clippy::unwrap_used` / `expect_used`): Flags `.Unwrap()`, `.UnwrapErr()`, `.Expect()`, and `.ExpectErr()` on `Result<T, TError>` / `Option<T>` in production code.
  - `FE0402` (`clippy::panic_in_result_fn`): Flags `throw` statements/expressions inside `[NoThrow]` or `Result<T, TError>`-returning methods.
  - `FE0403` (zero-alloc closure lint): Flags capturing lambdas in `ScopeGuard.Defer(() => ...)`, recommending `ScopeGuard.Defer(state, static s => ...)`.
  - `FE0404` (uninitialized struct guard): Catches `default` or parameterless `new()` of `Result<T, TError>` and `[DiscriminatedUnion]` structs at compile time.
  - Optional `<FerrousPedantic>true</FerrousPedantic>` MSBuild/globalconfig preset elevating `FE*` diagnostics to Rust-strict severities in one property.
- **Async & LINQ Combinators for `Ferrous.Results`:**
  - `MapAsync`, `AndThenAsync`, `OrElseAsync`, `MatchAsync` extensions on `Task<Result<T, TError>>` / `ValueTask<Result<T, TError>>`.
  - Optional LINQ query comprehension (`Select` / `SelectMany`) for ergonomic `?`-style error propagation chains.
  - NativeAOT-friendly `System.Text.Json` converters for `Result<T, TError>` and `Option<T>`.
- **Richer `Ferrous.Unions` Generation:**
  - Support `partial record` (class-backed) discriminated unions for recursive data structures (ASTs, trees, JSON values).
  - Support generic `[DiscriminatedUnion]` structs with type constraints (`where T : ...`) forwarded accurately.
  - Optional `System.Text.Json` source-generated polymorphism/tag serialization attributes.
- **Enhanced `Ferrous.Ownership` Flow Analysis:**
  - Local alias tracking (`var b = a; Consume(a); Use(b);`) to catch moves through simple local copies.
  - `ref` / `in` / `out` parameter awareness and `try`/`finally` edge-case refinements.

## Later (1.3+ — Advanced Rust Patterns for .NET)

- **Borrowing / Exclusivity Lints (`[Borrow]` / `[BorrowMut]`):**
  - Lightweight compile-time aliasing checks flagging simultaneous mutable + shared borrows of the same local in a single invocation (e.g., `Swap(ref x, ref x)` or `Copy(mutBuf, mutBuf)`).
- **Typestate Graph Visualization & Exhaustiveness:**
  - Source-generated Mermaid state diagrams from `[Typestate]` / `[ConsumesSelf]` graphs in XML docs or build artifacts.
  - Optional `[TerminalState]` / leak detection warning when an intermediate typestate falls out of scope without reaching a terminal state (linear types).
- **Drop-Order / Resource Leak Analyzer:**
  - Pair `Ferrous.Guard` and `IDisposable` with `[MustUse]` / CFG liveness to catch un-disposed `ScopeGuard` or linear handles on early-return paths.
