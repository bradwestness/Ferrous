# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.5.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (1.6 — Refined Types, `thiserror`-Style Errors & Concurrency Primitives)

- **Refined Value Primitives (`Ferrous.Results` + `[Newtype]` Validation):**
  - Zero-allocation `readonly struct` primitives: `NonZero<T>`, `NonEmptyString`, and `NonEmptyList<T>` with `[NoDefault]` and smart constructors returning `Option<T>` / `Result<T, TError>`.
  - Smart-constructor validation hooks on `[Newtype]` (e.g., `static partial Result<TInner, TError> Validate(...)`) generating `TryCreate(...)` returning `Result<TNewtype, TError>`.
- **`thiserror`-Style Error Unions & Safe Indexing Extensions:**
  - Extend `[DiscriminatedUnion]` with `[ErrorMessage("...")]` formatting and automatic `From` / conversion operators for ergonomic error composition across `Result<T, TError>` pipelines.
  - Safe `.Get(index)` / `.Get(key)` extension methods returning `Option<T>` for `T[]`, `ReadOnlySpan<T>`, `List<T>`, `IReadOnlyList<T>`, and `IReadOnlyDictionary<K, V>`.
- **Expanded Data-Owning Concurrency (`Ferrous.Concurrency`):**
  - `RwLock<T>` (`ref struct ReadGuard<T>` / `WriteGuard<T>`) and `AsyncRwLock<T>` (compiled with `.NET 11` `runtime-async=on`).
  - `OnceLock<T>` / `LazyLock<T>` for thread-safe one-time initialization without mutable `static` fields (`FE0501`).
  - Split-capability typed channels (`Sender<T>` / `Receiver<T>`) with `[Consuming]` close/handoff semantics.
- **Expanded IDE Quick-Fixes (`Ferrous.CodeFixes`):**
  - Quick-fixes for `FE0408` (insert `await` or `_ =`), `FE0410` (`int.Parse` → `int.TryParse`, `Dictionary[k]` → `TryGetValue`), and `FE0419` (convert `var` to `using var`).

## Next (2.0 — Deep Flow Analysis & "Ferrous Music Store" Course)

- **Bounds-Aware Indexing Safety (`clippy::indexing_slicing`):**
  - Flag unchecked `arr[i]` / `list[i]` / `span[i]` indexing inside `[NoThrow]` / strict scopes while recognizing proven loop (`0 <= i < len`) and length guards, suggesting `.Get(i)` returning `Option<T>`.
- **Cross-Method / Inter-Procedural Summaries:**
  - Propagate ownership (`[Consuming]`), borrow (`[Borrow]`/`[BorrowMut]`), `[NoThrow]`, and `[NoAlloc]` contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.
- **"Ferrous Music Store" Hands-On Course & Companion Repo:**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`ScopeGuard`, and `<FerrousPedantic>true</FerrousPedantic>`), paired with a multi-part blog series and linked from the Ferrous README/Wiki.

## Later (2.x+ — Next-Gen .NET / C# Alignment)

- **Next-Gen C# / .NET Native Light-Up:**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Structured Concurrency Scopes (`TaskScope`):**
  - Scoped task nurseries guaranteeing all spawned child tasks complete or cancel before leaving a `using` block (like Rust's `std::thread::scope` / `tokio::task::JoinSet`).
