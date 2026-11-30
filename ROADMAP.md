# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.0.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.1 — High-Value DX, Quick-Fixes & Rustdoc Parity)

- **Expanded `Ferrous.CodeFixes` (High Value / Low Effort):**
  - One-click IDE fixes for `FE0420` (rewrite `arr[i]` → `arr.Get(i)`), `FE0414` (wrap arithmetic in `checked(...)`), `FE0417` (insert `// SAFETY:` comment stub), and `FE0501` (wrap mutable `static` in `Mutex<T>` / `OnceLock<T>`).
- **`dotnet fe doc` Rustdoc Parity (High Value / Low–Medium Effort):**
  - Resolve `<see cref="..."/>` into clickable cross-page links, expand `<inheritdoc />` from base types and interfaces, and add a `--watch` local preview server.
- **`anyhow`-Style Error Context & `[Instrument]` Spans (High Value / Medium Effort):**
  - `.WithContext("...")` / `ErrorChain` on `Result<T, TError>` for structured error propagation, plus a zero-allocation `[Instrument]` source generator emitting `System.Diagnostics.Activity` spans automatically (like Rust's `#[tracing::instrument]`).

## Next (2.2 — Web/Data Ecosystem, Property Testing & Course)

- **ASP.NET Core & EF Core Integrations (High Value / Medium Effort):**
  - `Ferrous.AspNetCore`: first-class `Result<T, TError>` → `IResult` / `ProblemDetails` endpoint filters and `[Newtype]` route/query model binding.
  - `Ferrous.EntityFrameworkCore`: auto-generated `ValueConverter`s for `[Newtype]`, `NonZero<T>`, and `NonEmptyString`, plus `Result`-returning query helpers (`FirstOrErrAsync`, `SingleOrErrAsync`).
- **Property-Based Testing in `Ferrous.Testing` (Medium–High Value / Medium Effort):**
  - Zero-dependency `proptest`-style `PropAssert.ForAll(...)` with shrinking and built-in generators for `[DiscriminatedUnion]`, `[Newtype]`, `NonZero<T>`, and `NonEmptyString`.
- **"Ferrous Music Store" Hands-On Course & Companion Repo (High Value / High Effort):**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`TaskScope`/`ScopeGuard`, `Ferrous.AspNetCore`/`Ferrous.EntityFrameworkCore`, and `<FerrousPedantic>true</FerrousPedantic>`), paired with a multi-part blog series and linked from the Ferrous README/Wiki.

## Later (Long-Horizon Platform & Migration Tooling)

- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **IDE Migration Assistant (Medium Value / High Effort):**
  - Automated Roslyn refactorings for migrating legacy `try`/`catch` flows and nullable-DTO hierarchies to `Result<T, TError>` and `[DiscriminatedUnion]`.
