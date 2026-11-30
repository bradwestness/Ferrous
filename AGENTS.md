# AGENTS.md

Guidance for AI coding agents working in the **Ferrous** repository.

## North Star & Polyfill / Native Light-Up Philosophy

The overall goal of **Ferrous** is to bring **full Rust-like compile-time safety, zero-allocation primitives, and ergonomic diagnostics to .NET**—while staying ahead of the C# / .NET language roadmap:

- **Polyfill on current LTS (`.NET 10`), light up natively on newer SDKs (`.NET 11+` / C# 15+):** Whenever a Rust-inspired capability is landing or planned in C# / .NET, Ferrous provides an attribute/generator/analyzer polyfill on `.NET 10` and automatically detects & integrates with the native compiler/runtime metadata when targeting `.NET 11+`:
  - **Unions:** `[DiscriminatedUnion]` polyfills zero-boxing unions on `.NET 10` and automatically emits `[System.Runtime.CompilerServices.Union]` + `TryGetValue` protocol on `.NET 11` / C# 15.
  - **Closed Hierarchies:** `[Closed]` polyfills closed-hierarchy exhaustiveness (`FE0400`) on `.NET 10`, and `FE0400` automatically recognizes C# 15's native `closed` keyword (`System.Runtime.CompilerServices.IsClosedTypeAttribute`) on `.NET 11+`.
  - **Runtime Async:** All `net11.0` targets automatically compile with `<Features>runtime-async=on</Features>` via root `Directory.Build.targets`.
- **Design for upcoming C# 16 / `.NET 12+` (`csharplang`) directions:** Keep APIs and diagnostics aligned so future native features light up cleanly without breaking users:
  - **Non-defaultable value types (`csharplang#146`)** ↔ `[NoDefault]` (`FE0404`).
  - **Roles & Extension Members (`csharplang#5485` / `#5496`, C# 14/15 `extension` blocks)** ↔ `[Newtype]` and safe collection extensions.
  - **Memory / `unsafe` safety & inline struct union refinements** ↔ `FE0412` (defensive copies), `[NoAlloc]` (`FE0413`), `FE0417` (`// SAFETY:` comments), and zero-boxing `[DiscriminatedUnion]`.

## Project Overview

`Ferrous` is a family of zero-allocation .NET runtime primitives, Roslyn source generators, and static analyzers inspired by Rust:

- `src/Ferrous` — Top-level NuGet metapackage (`IncludeBuildOutput=false`) pulling in all `Ferrous.*` packages with `PrivateAssets="none"` so analyzers/generators flow transitively.
- `src/Ferrous.Core` — Shared attribute contracts (`[MustUse]`, `[DiscriminatedUnion]`, `[Newtype]`, `[Consuming]`, `[ConsumesSelf]`, `[Borrow]`, `[BorrowMut]`, `[Typestate]`, `[ThreadConfined]`, `[NoDefault]`, `[NoAlloc]`, `[Checked]`, `[Closed]`, `[Immutable]`), multi-targeted `netstandard2.0;net10.0;net11.0`.
- `src/Ferrous.Guard` — Stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`).
- `src/Ferrous.Results` — Allocation-free `readonly struct` `Result<T, TError>`, `Option<T>`, and `CheckedMath`.
- `src/Ferrous.Concurrency` — Data-owning `Mutex<T>` (`ref struct MutexGuard<T>`) and `AsyncMutex<T>` (`.NET 11` `runtime-async=on`).
- `src/Ferrous.Concurrency.Analyzers` — Thread-safety analyzers (`FE0500` `!Send`/`[ThreadConfined]`, `FE0501` mutable static state, `FE0502` lock-across-`await`, `netstandard2.0`).
- `src/Ferrous.Annotations` — Roslyn analyzer (`FE0001`) enforcing `[MustUse]` (`netstandard2.0`).
- `src/Ferrous.Unions` — Incremental source generators for zero-boxing `[DiscriminatedUnion]` (`FE0100`, with `.NET 11` `[Union]` light-up + JSON converters) and `[Newtype]` (`FE0101`, `netstandard2.0`).
- `src/Ferrous.Ownership` — CFG-based Roslyn analyzers (`FE0200`–`FE0203`) enforcing move semantics and borrowing exclusivity/escape (`netstandard2.0`).
- `src/Ferrous.States` — Roslyn analyzer (`FE0300`–`FE0303`) enforcing linear `[Typestate]` (`IsInitial`/`IsTerminal`) protocols (`netstandard2.0`).
- `src/Ferrous.Pedantic` — Clippy-style pedantic analyzers (`FE0400`–`FE0419`) + `<FerrousPedantic>true</FerrousPedantic>` strict preset (`netstandard2.0`).
- `src/Ferrous.CodeFixes` — Roslyn IDE quick-fixes (`FE0001`, `FE0301`, `FE0400`, `FE0401`, `FE0403`, `netstandard2.0`).
- `src/Ferrous.Tool` — `dotnet fe` CLI tool (`expand`, `graph`, `init`, `audit`).

## Repository Invariants

1. **Multi-targeting:** Runtime libraries target `net10.0;net11.0` (`Ferrous.Core` also targets `netstandard2.0`). Roslyn analyzers/generators target `netstandard2.0`. All `net11.0` targets compile with .NET 11 runtime async enabled (`<Features>runtime-async=on</Features>` via root `Directory.Build.targets`).
2. **Strict build settings:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `GenerateDocumentationFile=true`, NativeAOT/trimming analyzers (`IsAotCompatible`, `IsTrimmable` on non-`netstandard2.0` TFMs), and Central Package Management (`Directory.Packages.props`).
3. **Formatting & Modularity:**
   - Enforced in CI via `dotnet format --verify-no-changes --no-restore` and `.editorconfig` (`IDE0055`, `IDE2000`–`IDE2006`).
   - Roslyn maintainability rules (`CA1502` cyclomatic complexity, `CA1505` maintainability index, `CA1506` class coupling) are enabled on `src/**/*.cs` and treated as errors.
   - Keep classes cohesive and single-responsibility (target ≤ 400 lines per file/class). Never use `partial` classes purely to split a god class across files—instead decompose into focused collaborating classes (e.g., dedicated `*Command`, `*Emitter`, or `*Checker` types).
4. **Coverage floor:** CI enforces >= 90.0% line coverage per package.
5. **Dogfooding policy:**
   - Production libraries (`Ferrous.Guard`, `Ferrous.Results`) and `Ferrous.Tool` dogfood `Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States`, and `Ferrous.Pedantic` as compile-time analyzers (`OutputItemType="Analyzer" ReferenceOutputAssembly="false" PrivateAssets="all"`).
   - All `tests/` projects dogfood `Ferrous.Annotations`, `Ferrous.Ownership`, and `Ferrous.States`.
   - CI dogfoods `Ferrous.Tool` by running `dotnet fe audit .` against the repository itself.
   - Keep `netstandard2.0` Roslyn analyzer/generator DLLs self-contained (no runtime dependencies on `Ferrous.Guard` or `Ferrous.Results`), and keep a la carte runtime packages decoupled from one another.
6. **Diagnostic Design Standards (Rust-Style Messages):**
   - Every `FE*` diagnostic message MUST follow the Rust-inspired structure: concise lowercase problem summary + optional `(note: ...)` context + actionable `; help: ...` fix hint (e.g., `use of moved value 'buf': value moved into 'Send()' at line 14; help: reassign 'buf' before reusing it, or avoid consuming it`).
   - Whenever a diagnostic has a secondary causal site (such as a move/consumption site in `Ferrous.Ownership`), attach it via `additionalLocations` in `Diagnostic.Create(...)` and reference the line/symbol in the message.
   - Every `DiagnosticDescriptor` MUST set `helpLinkUri` to the corresponding Ferrous Wiki guide (`https://github.com/bradwestness/Ferrous/wiki/<Page>`).
   - Keep `AnalyzerReleases.Shipped.md` / `AnalyzerReleases.Unshipped.md` up to date for all rules.
7. **Documentation:**
   - Wiki pages live in `docs/` and auto-sync to the GitHub Wiki via `.github/workflows/publish-wiki.yml`.
   - Every package under `src/Ferrous.*/` should have its own concise `README.md` (packed via `src/Directory.Build.props`, falling back to the root `README.md` for the `Ferrous` metapackage).
   - Keep the root `README.md` updated with examples and status as each phase is implemented, using absolute `https://github.com/bradwestness/Ferrous/...` URLs for NuGet.org compatibility.
   - Update `CHANGELOG.md` under `## [Unreleased]` for notable changes.
   - Keep `ROADMAP.md` forward-looking: remove shipped items (they live in `CHANGELOG.md`) and promote upcoming items up through **Now / Next / Later** rather than leaving checked-off items behind.

## Standard Verification Commands

```bash
dotnet format --verify-no-changes
dotnet build -c Release
dotnet test -c Release
dotnet pack -c Release -o ./artifacts
```
