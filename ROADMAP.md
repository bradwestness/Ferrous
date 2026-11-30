# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.5.0` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (v2.6 — Deep Ownership, Memory/Type Correctness, Deadlock Detection & Full Code-Fix Parity)

- **Deepening Existing Analyzers:**
  - **`FE0202` / `FE0203`** (`Ferrous.Ownership`): Upgrade `BorrowAnalyzer` to multi-statement CFG borrow aliasing, local-alias escape tracking, and collection-store escape detection.
  - **`FE0418`** (`Ferrous.Pedantic`): Deepen `[Immutable]` enforcement across `ref`/`out`/`[BorrowMut]` passing, local aliases, and non-`readonly` struct methods.
  - **`FE0421` / `FE0422`** (`Ferrous.Pedantic`): Expand interprocedural `[NoThrow]` / `[NoAlloc]` call-graph summarization to same-compilation `public`/`protected` non-virtual methods.
- **Additional Rust-Level Analyzers:**
  - **Memory & `unsafe`:** Dangling `fixed` / `stackalloc` pointer escape; `Unsafe.As<TFrom, TTo>` / `MemoryMarshal.Cast` layout and reference-type reinterpretation checks.
  - **Type System & Panics:** Division/modulo by potentially zero denominator in `[NoThrow]` / `[Checked]` scopes; mutable fields/properties in `GetHashCode()` and mutable `Dictionary`/`HashSet` keys (`clippy::mutable_key_type`); undisposed owned `IDisposable`/`IAsyncDisposable` fields (Rust `Drop` glue); opt-in wildcard `_` arm warning on enums/`[Closed]`/`[DiscriminatedUnion]` (`clippy::wildcard_enum_match_arm`); unconditional recursion (`clippy::unconditional_recursion`); struct `IEquatable<T>` boxing in hash collections.
  - **Concurrency:** Whole-compilation static lock-order inversion / deadlock cycle detection across `Mutex<T>`, `AsyncMutex<T>`, `RwLock<T>`, `Lock`, and `SemaphoreSlim`; dropped `CancellationToken` propagation in `async` methods.
- **Remaining IDE Code Fixes (`Ferrous.CodeFixes`):**
  - `FE0408` (add `await` + `async Task`), `FE0405` (generate private `System.Threading.Lock` field), `FE0412` (add `readonly` to non-mutating struct member), `FE0428` (`ImmutableArray<T>` / `ImmutableDictionary<K, V>`), `FE0416` (float epsilon tolerance), `FE0406` (`ArgumentNullException.ThrowIfNull` / `Option.FromNullable`), `FE0411` (`throw;` / `return Result.Err(...)`), and `FE0302` (`var next =`).
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes`, and `dotnet fe` based on real-world production usage and community requests.

## Later (Tracking Against Future C# / .NET Language & CLR Evolution)

These Rust guarantees currently sit beyond what Roslyn analyzers and libraries alone can enforce on .NET without compiler/runtime support; Ferrous tracks them so we can light up natively if future C# / CLR releases unlock them:

- **Whole-Program Lifetime Parameters (`'a`) & Heap Alias-XOR-Mutability:** C# provides `ref struct` / `scoped` for stack lifetimes and Ferrous enforces `[Borrow]` / `[BorrowMut]` across annotated boundaries, but airtight heap-graph borrow checking requires native compiler support in `csc`.
- **Runtime-Unbreakable Affine / Linear Types Across Unconstrained Generics & Reflection:** `[NoDefault]` and `[Typestate]` are verified statically by Roslyn, but preventing `default(T)` inside unconstrained generics or `Activator.CreateInstance` requires language/runtime non-defaultable value types (`csharplang#146`).
- **First-Class `?` Error-Propagation Syntax:** Railway combinators and LINQ `SelectMany` bridge the gap ergonomically today; native early-return propagation for `Result<T, E>` / `Option<T>` would require C# language syntax.
- **Deterministic GC-Free Heap Deallocation:** `ScopeGuard` and `FE0419` deliver Rust-grade RAII for handles, locks, and transactions, while general heap memory remains managed by the .NET tracing GC.
