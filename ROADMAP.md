# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.3.1` and the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/)), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.4 — Async Railway Ergonomics & Outbound HTTP)

- **Async `Result` / `Option` Railway Combinators (`Ferrous.Results`) (High Value / Low Effort):**
  - Closest C# equivalent to Rust's `?` operator for multi-step pipelines: `BindAsync`, `MapAsync`, `MapErrAsync`, `Ensure`, `Tap`, `Zip`, and LINQ `SelectMany` query-comprehension support on `Result<T, TError>`, `Option<T>`, and `Task<Result<T, TError>>`.
- **Exception-Free Outbound HTTP (`Ferrous.Http` / `HttpClient` Extensions) (High Value / Low–Medium Effort):**
  - `GetResultAsync<T>`, `PostResultAsync<TReq, TRes>`, `PutResultAsync`, and `DeleteResultAsync` returning `Task<Result<T, HttpError>>` (a zero-boxing `[DiscriminatedUnion]` of `NetworkError`, `Timeout`, `HttpStatus(int, string)`, and `DeserializationError`)—completing the DB (`Ferrous.EntityFrameworkCore`) + Inbound HTTP (`Ferrous.AspNetCore`) + Outbound HTTP triangle.
- **Additional Safety Lints & Cargo Parity (Medium Value / Low Effort):**
  - `FE0428`: flag mutable collection properties (`List<T>`, `Dictionary<K, V>`) exposed on `public record` / `[Immutable]` DTOs.
  - `dotnet fe bench`: lightweight `cargo bench`-style wrapper for running BenchmarkDotNet suites.

## Next (Long-Horizon Platform & Native Light-Up)

- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
- **Community & Ecosystem Feedback:**
  - Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.CodeFixes`, and `dotnet fe` based on real-world production usage and community requests.
