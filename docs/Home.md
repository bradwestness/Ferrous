<p align="center">
  <img src="https://raw.githubusercontent.com/bradwestness/Ferrous/main/assets/logo.png" alt="Ferrous Logo" width="128" height="128" />
</p>

# Ferrous Wiki

Welcome to the **Ferrous** documentation!

`Ferrous` brings Rust's compile-time guarantees, zero-allocation primitives, and ergonomic diagnostics to .NET (`net10.0` and `net11.0`, with `.NET 11` C# 15 `[Union]` light-up and `runtime-async=on`).

Each guide walks through realistic usage examples and explains what Rust and Ferrous add over vanilla .NET—turning subtle runtime bugs, races, and hidden allocations into compile-time checks.

## Quick Links

- [[Getting Started|Getting-Started]] — Install `Ferrous` (metapackage) or individual packages
- [[Scope Guards|Scope-Guards]] — Zero-allocation `ref struct` RAII defer/rollback guards
- [[Results & Options|Results-and-Options]] — Allocation-free `Result<T, TError>` and `Option<T>` with async & LINQ combinators
- [[Concurrency & Analyzers|Concurrency-Analyzers]] — Data-owning `Mutex<T>` / `AsyncMutex<T>` + `FE0500`–`FE0501` thread-safety checks
- [[Discriminated Unions|Discriminated-Unions]] — Zero-boxing `[DiscriminatedUnion]` generator with `.NET 11` C# 15 light-up
- [[MustUse Analyzer|MustUse-Analyzer]] — `FE0001` `[MustUse]` enforcement
- [[Ownership Analyzer|Ownership-Analyzer]] — `FE0200`–`FE0203` CFG-based move semantics & borrowing exclusivity/escape
- [[Typestate Protocol|Typestate-Protocol]] — `FE0300`–`FE0303` linear state machines & terminal-state leak checks
- [[Pedantic Analyzers|Pedantic-Analyzers]] — `FE0400`–`FE0409` Clippy-style lints + `<FerrousPedantic>true</FerrousPedantic>`
- [[CLI Tool|CLI-Tool]] — `dotnet fe` (`expand`, `graph`, `init`, `audit`)
- [Roadmap](https://github.com/bradwestness/Ferrous/blob/main/ROADMAP.md) — Now / Next / Later roadmap
