# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.2.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.3 — Production Web/Data Polish & Migration Round 2)

- **Web & Data Polish (`Ferrous.AspNetCore` & `Ferrous.EntityFrameworkCore`) (High Value / Low–Medium Effort):**
  - OpenAPI schema transformers (`.NET 10+` `Microsoft.AspNetCore.OpenApi`) so `[Newtype]`, `NonEmptyString`, `NonZero<T>`, and `[DiscriminatedUnion]` render clean primitive / `oneOf` OpenAPI schemas.
  - Zero-boilerplate EF Core `[Newtype]` convention discovery (`UseFerrousNewtypes()`) to eliminate per-property `.HasNewtypeConversion(...)` wiring.
  - End-to-end relational SQLite query translation tests for `Ferrous.EntityFrameworkCore` and `TestServer` HTTP pipeline tests for `Ferrous.AspNetCore`.
- **Migration Assistant Round 2 (`Ferrous.CodeFixes` & `dotnet fe migrate`) (High Value / Medium Effort):**
  - Additional IDE `Ctrl+.` refactorings: `lock (_gate)` + protected field → `Mutex<T>`, and `abstract record` hierarchy / fat nullable DTO → `[DiscriminatedUnion]`.
  - Expanded `dotnet fe migrate --apply` batch rewrites (safe `FE0409` sync-over-async, `FE0427` redundant `.Unwrap()`, and progressive `.editorconfig` severity ramping).
- **Property-Based Testing Completeness (`Ferrous.Testing`) (Medium Value / Low Effort):**
  - `PropAssert.ForAllAsync(...)` for testing async services, `AsyncMutex<T>`, `TaskScope`, and EF Core repositories.
  - Additional built-in generators (`Gen.Guid()`, `Gen.Decimal()`, `Gen.DateTimeOffset()`, 3-arg `ForAll`) and generator helpers for `[Newtype]` and `[DiscriminatedUnion]` types.

## Next (Course & Showcase)

- **"Ferrous Music Store" Hands-On Course & Companion Repo (High Value / High Effort):**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`TaskScope`/`ScopeGuard`, `Ferrous.AspNetCore`/`Ferrous.EntityFrameworkCore`, and `<FerrousPedantic>true</FerrousPedantic>`), publishing its own live `dotnet fe doc` API site (showcasing `[DiscriminatedUnion]` tables, `[Newtype]` cards, and embedded Mermaid `[Typestate]` graphs), paired with a multi-part blog series and linked from the Ferrous README/Wiki.

## Later (Long-Horizon Platform)

- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
