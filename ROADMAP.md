# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.1.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.2 — Web/Data Ecosystem, Property Testing & Migration Assistant)

- **ASP.NET Core & EF Core Integrations (High Value / Medium Effort):**
  - `Ferrous.AspNetCore`: first-class `Result<T, TError>` → `IResult` / `ProblemDetails` endpoint filters and `[Newtype]` route/query model binding.
  - `Ferrous.EntityFrameworkCore`: auto-generated `ValueConverter`s for `[Newtype]`, `NonZero<T>`, and `NonEmptyString`, plus `Result`-returning query helpers (`FirstOrErrAsync`, `SingleOrErrAsync`).
- **IDE Migration Assistant & `dotnet fe migrate` (High Value / Medium–High Effort):**
  - On-demand Roslyn `CodeRefactoringProvider`s in `Ferrous.CodeFixes` (works in VS, VS Code, and Rider) to convert `throw`/`try-catch` → `Result<T, TError>`, `T?` → `Option<T>`, fat DTOs/`abstract record` → `[DiscriminatedUnion]`, `lock`+field → `Mutex<T>`, and primitives → `[Newtype]`.
  - `dotnet fe migrate <path> [--report | --apply]` for progressive codebase migration audits and safe mechanical batch rewrites.
- **Property-Based Testing in `Ferrous.Testing` (Medium–High Value / Medium Effort):**
  - Zero-dependency `proptest`-style `PropAssert.ForAll(...)` with shrinking and built-in generators for `[DiscriminatedUnion]`, `[Newtype]`, `NonZero<T>`, and `NonEmptyString`.

## Next (Long-Horizon Platform & Course)

- **"Ferrous Music Store" Hands-On Course & Companion Repo (High Value / High Effort):**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`TaskScope`/`ScopeGuard`, `Ferrous.AspNetCore`/`Ferrous.EntityFrameworkCore`, and `<FerrousPedantic>true</FerrousPedantic>`), publishing its own live `dotnet fe doc` API site (showcasing `[DiscriminatedUnion]` tables, `[Newtype]` cards, and embedded Mermaid `[Typestate]` graphs), paired with a multi-part blog series and linked from the Ferrous README/Wiki.
- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
