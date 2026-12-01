# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and self-explaining `rustc`-style diagnostics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`). Built for strict `TreatWarningsAsErrors` CLI and **agentic coding loops**, where the compiler catches bugs and tells the author (human or AI) exactly how to fix them in one pass.

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v3.1.1` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (High-Value Zero-Allocation Primitives & Coverage Hardening)

Ordered by everyday C# value and dependency order:

- **RAII Pooled Buffers (`RentedBuffer<T>` → `SmallBuffer<T>`):**
  - `[MustUse] ref struct RentedBuffer<T>` wrapping `ArrayPool<T>.Shared.Rent(length)` with exact-length `.Span` slicing, automatic reference clearing on dispose, and double-return prevention (companion to `ArrayPoolSafetyAnalyzer`).
  - `[MustUse] ref struct SmallBuffer<T>` (builds on `RentedBuffer<T>` pooling semantics): starts on a caller-provided `stackalloc` `Span<T>` and transparently spills to `ArrayPool<T>.Shared` only when capacity is exceeded.
- **Zero-Allocation Span Slicing & Iterators (`TrySplitOnce`, `TryRSplitOnce`, `Windows`, `Chunks`):**
  - Allocation-free `ReadOnlySpan<char>` splitting (`key=value`, `Header: Value`, `host:port`) and duck-typed `ref struct` `foreach` enumerators (`Windows(n)`, `Chunks(n)`) over `ReadOnlySpan<T>` / `Span<T>`.
- **Monotonic Clock Primitive (`Instant`):**
  - `[NoDefault] readonly struct Instant` wrapping `Stopwatch.GetTimestamp()` with `TimeProvider` integration, `Elapsed()`, and `DurationSince()` (runtime companion to `TimeDisciplineAnalyzer`).
- **Real-World Precision & Coverage Hardening:**
  - Stress-test the analyzer suite against `FerrousMusicStore` and external production .NET codebases to eliminate edge-case false positives in agentic coding loops.
  - Maintain ≥ 90% line coverage across every package with exact-span (`CompileAssert.VerifySpans`) tests.

## Next (Complementary Zero-Allocation Primitives & Ecosystem Evolution)

- **Clone-on-Write (`CowStr` & `CowMemory<T>`):**
  - `readonly ref struct CowStr` (borrowed `ReadOnlySpan<char>` vs. owned `string` / optional `RentedBuffer<char>`) and heap-storable `readonly struct CowMemory<T>` for zero-allocation fast paths in escaping, normalization, and formatting.
- **Zero-Closure RAII State & Memory Helpers (`ScopedValue<T>`, `Mem.Take`, `Mem.Replace`):**
  - `[MustUse] ref struct ScopedValue<T>` using C# `ref` fields for delegate-free temporary mutation and guaranteed restoration on scope exit, alongside inlined `Mem.Take` / `Mem.Replace` helpers in `Ferrous.Guard`.
- **Zero-Allocation Non-Empty Spans (`NonEmptyReadOnlySpan<T>` & `NonEmptySpan<T>`):**
  - Stack-only `[NoDefault] readonly ref struct` counterparts to `NonEmptyList<T>` exposing guaranteed-safe `Head`, `Tail`, and `NonZero<int>` `Length`.
- **Single-Threaded Value-Type Lazy (`OnceCell<T>`):**
  - Zero-lock, zero-heap-wrapper `[ThreadConfined]` `struct OnceCell<T>` counterpart to `OnceLock<T>`, enforced single-threaded at compile time via `FE0500`.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes` (e.g., quick-fixes for v2.6–v3.0 rules), and `dotnet fe` based on real-world production usage and community requests.

## Later (Specialized Primitives & Hard Language / CLR Wall)

### Specialized Zero-Allocation Primitives

- **Fixed-Capacity Inline Collections (`[InlineVec(Capacity)]`, `FixedList<T>`, `FixedRingBuffer<T>`):**
  - `Span<T>`-backed fixed lists/ring buffers and source-generated `[InlineArray]`-backed inline collections (`TryPush`, `TryPop`, `AsSpan()`) pairing with `InlineArraySafetyAnalyzer`.

### Hard Language / CLR Wall (Tracking Future C# & Runtime Evolution)

These four Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators and LINQ `SelectMany` bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` requires C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, and `FE0439` deliver Rust-grade RAII for handles, locks, pools, and transactions, while general heap memory remains managed by the .NET tracing GC.
