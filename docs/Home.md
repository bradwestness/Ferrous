# Ferrous Wiki

Welcome to the **Ferrous** documentation!

`Ferrous` brings Rust quality-of-life primitives, Roslyn source generators, and static analyzers to .NET—starting with zero-allocation RAII scope guards (`Ferrous.Guard`) and functional `Result<T, TError>` / `Option<T>` (`Ferrous.Results`), and expanding into zero-boxing discriminated unions, `[MustUse]` diagnostics, and affine ownership / typestate verification.

## Quick Links

- [[Getting Started|Getting-Started]] — Install `Ferrous` (metapackage) or individual packages
- [[Scope Guards|Scope-Guards]] — Zero-allocation `using var` defer/drop guards
- [[Results & Options|Results-and-Options]] — Allocation-free `Result<T, TError>` and `Option<T>`
- [[Discriminated Unions|Discriminated-Unions]] — Zero-boxing `[DiscriminatedUnion]` generator with `.NET 11` C# 15 light-up
- [[MustUse Analyzer|MustUse-Analyzer]] — `FE0001` `[MustUse]` enforcement
- [[Ownership Analyzer|Ownership-Analyzer]] — `FE0200`/`FE0201` CFG-based move semantics
- [[Typestate Protocol|Typestate-Protocol]] — `FE0300`/`FE0301`/`FE0302` linear state machines
- [[Pedantic Analyzers|Pedantic-Analyzers]] — `FE0400`–`FE0404` Clippy-style lints + `<FerrousPedantic>true</FerrousPedantic>`
- [[CLI Tool|CLI-Tool]] — `dotnet fe` (`expand`, `graph`, `init`, `audit`)
- [Roadmap](https://github.com/bradwestness/Ferrous/blob/main/ROADMAP.md) — Now / Next / Later roadmap
