# AGENTS.md

Guidance for AI coding agents working in the **Ferrous** repository.

## Project Overview

`Ferrous` is a family of zero-allocation .NET runtime primitives, Roslyn source generators, and static analyzers inspired by Rust:

- `src/Ferrous` — Top-level NuGet metapackage (`IncludeBuildOutput=false`) pulling in all `Ferrous.*` packages with `PrivateAssets="none"` so analyzers/generators flow transitively.
- `src/Ferrous.Core` — Shared attribute contracts (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`, `[Typestate]`), multi-targeted `netstandard2.0;net10.0;net11.0`.
- `src/Ferrous.Guard` — Stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`).
- `src/Ferrous.Results` — Allocation-free `readonly struct` `Result<T, TError>` and `Option<T>`.
- `src/Ferrous.Annotations` — Roslyn analyzer (`FE0001`) enforcing `[MustUse]` (`netstandard2.0`).
- `src/Ferrous.Unions` — Incremental source generator (`FE0100`) for zero-boxing `[DiscriminatedUnion]` structs with automatic `.NET 11` `[Union]` light-up (`netstandard2.0`).
- `src/Ferrous.Ownership` — CFG-based Roslyn analyzer (`FE0200`/`FE0201`) enforcing `[Consuming]` and `[ConsumesSelf]` move semantics (`netstandard2.0`).
- `src/Ferrous.States` — Roslyn analyzer (`FE0300`/`FE0301`/`FE0302`) enforcing linear `[Typestate]` protocols (`netstandard2.0`).

## Repository Invariants

1. **Multi-targeting:** Runtime libraries target `net10.0;net11.0` (`Ferrous.Core` also targets `netstandard2.0`). Roslyn analyzers/generators target `netstandard2.0`. All `net11.0` targets compile with .NET 11 runtime async enabled (`<Features>runtime-async=on</Features>` via root `Directory.Build.targets`).
2. **Strict build settings:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `GenerateDocumentationFile=true`, NativeAOT/trimming analyzers (`IsAotCompatible`, `IsTrimmable` on non-`netstandard2.0` TFMs), and Central Package Management (`Directory.Packages.props`).
3. **Formatting:** Enforced in CI via `dotnet format --verify-no-changes --no-restore` and `.editorconfig` (`IDE0055`, `IDE2000`–`IDE2006`).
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
