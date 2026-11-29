# Contributing to Ferrous

Thank you for your interest in contributing to **Ferrous** (`Ferrous`, `Ferrous.Core`, `Ferrous.Guard`, `Ferrous.Results`, and upcoming Roslyn generator/analyzer packages).

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (runtime packages multi-target `net10.0;net11.0`)

## Repository Principles

Please keep these core invariants in mind when submitting changes:

1. **Zero unnecessary dependencies in `src/`:**
   - Runtime packages (`Ferrous.Core`, `Ferrous.Guard`, `Ferrous.Results`) depend only on the .NET BCL and `Ferrous.Core`.
   - Future Roslyn generator/analyzer packages (`Ferrous.Unions`, `Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States`) target `netstandard2.0` and depend only on `Microsoft.CodeAnalysis.CSharp`.
2. **Strict build hygiene:** `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, NativeAOT/trimming analyzers (`IsAotCompatible`, `IsTrimmable`), XML doc comments on all public APIs, and Central Package Management (`Directory.Packages.props`) are enabled solution-wide.
3. **90% line coverage floor:** CI enforces at least **90.0%** line coverage on each package. Add unit tests for new behavior and edge cases.
4. **Zero-allocation hot paths:** Keep runtime primitives stack-allocated (`readonly struct` / `ref struct`) and avoid closure or boxing allocations.

## Local Development Workflow

```bash
# Restore and build (Release, net10.0 + net11.0)
dotnet build -c Release

# Run all unit tests
dotnet test -c Release

# Verify code formatting (enforced in CI)
dotnet format --verify-no-changes

# Pack all NuGet packages locally
dotnet pack -c Release -o ./artifacts
```

## Documentation & Changelog

- User-facing documentation lives in [`docs/`](docs/) and automatically syncs to the GitHub Wiki on push to `main`.
- Keep links in [`README.md`](README.md) as **absolute URLs** (`https://github.com/bradwestness/Ferrous/...`) so they render properly on NuGet.org.
- For notable user-facing changes, add an entry under `## [Unreleased]` in [`CHANGELOG.md`](CHANGELOG.md) following [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## Pull Requests

1. Fork the repository and create a branch from `main`.
2. Make focused, well-tested changes.
3. Run `dotnet format --verify-no-changes`, `dotnet build -c Release`, and `dotnet test -c Release`.
4. Open a pull request describing the motivation, changes, and test results.
