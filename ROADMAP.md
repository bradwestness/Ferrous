# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.7.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.0 — Deep Flow Analysis & Bounds-Aware Safety)

- **Bounds-Aware Indexing Safety (`clippy::indexing_slicing`):**
  - Flag unchecked `arr[i]` / `list[i]` / `span[i]` indexing inside `[NoThrow]` / strict scopes while recognizing proven loop (`0 <= i < len`) and length guards, suggesting `.Get(i)` returning `Option<T>`.
- **Cross-Method / Inter-Procedural Summaries:**
  - Propagate ownership (`[Consuming]`), borrow (`[Borrow]`/`[BorrowMut]`), `[NoThrow]`, and `[NoAlloc]` contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.

## Next ("Ferrous Music Store" Course & Structured Concurrency)

- **"Ferrous Music Store" Hands-On Course & Companion Repo:**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`ScopeGuard`, and `<FerrousPedantic>true</FerrousPedantic>`), paired with a multi-part blog series and linked from the Ferrous README/Wiki.
- **Structured Concurrency (`TaskScope`):**
  - Structured concurrency `TaskScope` nurseries guaranteeing spawned child tasks complete or cancel before leaving a `using` block (`std::thread::scope` / `tokio::task::JoinSet`).

## Later (Next-Gen C# / .NET Native Light-Up)

- **Next-Gen C# / .NET Native Light-Up:**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
