# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.0.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.1 — High-Value DX, Clippy Lints, Quick-Fixes & Rustdoc Parity)

- **Expanded `Ferrous.CodeFixes` (High Value / Low Effort):**
  - One-click IDE fixes for `FE0407` (`async void` → `async Task`), `FE0409` (`.Result`/`.Wait()`/`GetResult()` → `await`, `Thread.Sleep` → `await Task.Delay`), `FE0414`/`FE0415` (wrap arithmetic/casts in `checked(...)`), `FE0417` (insert `// SAFETY:` comment stub), `FE0420` (`arr[i]` → `arr.Get(i)`), and `FE0501` (wrap mutable `static` in `Mutex<T>` / `OnceLock<T>`).
- **Clippy-Parity Pedantic & Concurrency Lints (High Value / Low–Medium Effort):**
  - `FE0423` (`clippy::large_enum_variant` — flag oversized inline `[DiscriminatedUnion]` structs), `FE0424` (`clippy::todo` — flag `NotImplementedException` in non-test builds), `FE0425` (`clippy::needless_collect` — flag unnecessary `.ToList()`/`.ToArray()` before `.Count`/`.Any()`/read-only `foreach`), `FE0426` (`clippy::print_stdout` — flag stray `Console.Write*` in class libraries), `FE0427` (`clippy::manual_map` / `unnecessary_unwrap` — suggest `.TryGetOk(...)` / `.Map(...)`), and `FE0503` (flag detached `Task.Run` when a `TaskScope` is in scope).
- **`dotnet fe doc` Rustdoc Parity (High Value / Low–Medium Effort):**
  - Resolve `<see cref="..."/>` into clickable cross-page links, expand `<inheritdoc />` from base types and interfaces, and add a `--watch` local preview server.
- **`anyhow`-Style Error Context & `[Instrument]` Spans (High Value / Medium Effort):**
  - `.WithContext("...")` / `ErrorChain` on `Result<T, TError>` for structured error propagation, plus a zero-allocation `[Instrument]` source generator emitting `System.Diagnostics.Activity` spans automatically (like Rust's `#[tracing::instrument]`).

## Next (2.2 — Web/Data Ecosystem, Property Testing & Migration Assistant)

- **ASP.NET Core & EF Core Integrations (High Value / Medium Effort):**
  - `Ferrous.AspNetCore`: first-class `Result<T, TError>` → `IResult` / `ProblemDetails` endpoint filters and `[Newtype]` route/query model binding.
  - `Ferrous.EntityFrameworkCore`: auto-generated `ValueConverter`s for `[Newtype]`, `NonZero<T>`, and `NonEmptyString`, plus `Result`-returning query helpers (`FirstOrErrAsync`, `SingleOrErrAsync`).
- **IDE Migration Assistant & `dotnet fe migrate` (High Value / Medium–High Effort):**
  - On-demand Roslyn `CodeRefactoringProvider`s in `Ferrous.CodeFixes` (works in VS, VS Code, and Rider) to convert `throw`/`try-catch` → `Result<T, TError>`, `T?` → `Option<T>`, fat DTOs/`abstract record` → `[DiscriminatedUnion]`, `lock`+field → `Mutex<T>`, and primitives → `[Newtype]`.
  - `dotnet fe migrate <path> [--report | --apply]` for progressive codebase migration audits and safe mechanical batch rewrites.
- **Property-Based Testing in `Ferrous.Testing` (Medium–High Value / Medium Effort):**
  - Zero-dependency `proptest`-style `PropAssert.ForAll(...)` with shrinking and built-in generators for `[DiscriminatedUnion]`, `[Newtype]`, `NonZero<T>`, and `NonEmptyString`.

## Later (Long-Horizon Platform & Course)

- **"Ferrous Music Store" Hands-On Course & Companion Repo (High Value / High Effort):**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`TaskScope`/`ScopeGuard`, `Ferrous.AspNetCore`/`Ferrous.EntityFrameworkCore`, and `<FerrousPedantic>true</FerrousPedantic>`), paired with a multi-part blog series and linked from the Ferrous README/Wiki.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
