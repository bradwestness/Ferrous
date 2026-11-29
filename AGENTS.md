# AGENTS.md

Guidance for AI coding agents working in the **Ferrous** repository.

## Project Overview

`Ferrous` is a family of zero-allocation .NET runtime primitives, Roslyn source generators, and static analyzers inspired by Rust:

- `src/Ferrous` — Top-level NuGet metapackage (`IncludeBuildOutput=false`) pulling in all `Ferrous.*` packages with `PrivateAssets="none"` so analyzers/generators flow transitively.
- `src/Ferrous.Core` — Shared attribute contracts (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`), multi-targeted `netstandard2.0;net10.0;net11.0`.
- `src/Ferrous.Guard` — Stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`).
- `src/Ferrous.Results` — Allocation-free `readonly struct` `Result<T, TError>` and `Option<T>`.
- Planned Phases 2 & 3 (see `ROADMAP.md`): `Ferrous.Unions`, `Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States` (`netstandard2.0` Roslyn packages).

## Repository Invariants

1. **Multi-targeting:** Runtime libraries target `net10.0;net11.0` (`Ferrous.Core` also targets `netstandard2.0`). Roslyn analyzers/generators target `netstandard2.0`.
2. **Strict build settings:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `GenerateDocumentationFile=true`, NativeAOT/trimming analyzers (`IsAotCompatible`, `IsTrimmable` on non-`netstandard2.0` TFMs), and Central Package Management (`Directory.Packages.props`).
3. **Formatting:** Enforced in CI via `dotnet format --verify-no-changes --no-restore` and `.editorconfig` (`IDE0055`, `IDE2000`–`IDE2006`).
4. **Coverage floor:** CI enforces >= 90.0% line coverage per package.
5. **Documentation:**
   - Wiki pages live in `docs/` and auto-sync to the GitHub Wiki via `.github/workflows/publish-wiki.yml`.
   - Every package under `src/Ferrous.*/` should have its own concise `README.md` (packed via `src/Directory.Build.props`, falling back to the root `README.md` for the `Ferrous` metapackage).
   - Keep the root `README.md` updated with examples and status as each phase is implemented, using absolute `https://github.com/bradwestness/Ferrous/...` URLs for NuGet.org compatibility.
   - Update `CHANGELOG.md` under `## [Unreleased]` for notable changes.

## Standard Verification Commands

```bash
dotnet format --verify-no-changes
dotnet build -c Release
dotnet test -c Release
dotnet pack -c Release -o ./artifacts
```
