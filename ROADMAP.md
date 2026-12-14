# Ferrous Roadmap

Shipped features live in [CHANGELOG.md](CHANGELOG.md).

## Now

- **`Ferrous.CodeFixes` plain-C# quick-fixes** — Add automated code fixes for `FE0429` (unchecked enum cast), `FE0434` (undisposed field), `FE0444` (culture-dependent formatting), `FE0445` (ambient clock access), `FE0506` (`CancellationToken` propagation), and `FE0507` (`ValueTask` misuse).
- **Nightly Faultline DST fuzzing workflow** — Run scheduled high-seed Faultline `2.0.0` (DPOR + PCT) fuzzing (`FAULTLINE_SEED_MULTIPLIER=50`) on `tests/Ferrous.Simulation.Tests` across `.NET 10` and `.NET 11` (`runtime-async=on`).
- **External OSS analyzer sweeps** — Run `dotnet fe check --warn-only --sarif --summary` and `action.yml` against external .NET repositories ([OSS Analyzer Sweep](docs/OSS-Analyzer-Sweep.md)) and turn edge cases into exact-span (`CompileAssert.VerifySpans`) regression tests.
- **File-size baseline paydown** — Refactor remaining legacy files in [`scripts/file-size-baseline.txt`](scripts/file-size-baseline.txt) below the 500-line ceiling while keeping ≥ 90% line coverage per package.

## Next

- **GitHub Marketplace release for `action.yml`** — Publish the `Ferrous Check` composite action with moving major tags (e.g., `@v3`) synced to `Ferrous.Tool` releases.
- **`.NET 12` / C# 16+ native light-ups** — Align `[NoDefault]` with non-defaultable value types (`csharplang#146`), `[Newtype]` with roles & extension members (`csharplang#5485` / `#5496`), and `[DiscriminatedUnion]` with inline struct union refinements.
- **Ecosystem integrations** — Expand `Ferrous.AspNetCore`, `Ferrous.EntityFrameworkCore`, `Ferrous.Http`, `Ferrous.CodeFixes`, and `dotnet fe` based on production adoption feedback.

## Later (Blocked on C# / CLR)

- **Whole-program heap lifetimes (`'a`) & alias-XOR-mutability** — Needs `csc` borrow checking beyond `ref struct` / `scoped` and `[Borrow]` / `[BorrowMut]`.
- **Runtime-enforced non-defaultable types** — Preventing `default(T)` across unconstrained generics and reflection requires runtime support (`csharplang#146`).
- **First-Class `?` error-propagation syntax** — Native early-return operator for `Result<T, E>` and `Option<T>`.
- **Deterministic GC-free heap deallocation** — General heap lifetime management beyond RAII handles (`ScopeGuard`, `FE0419`, `FE0434`, `FE0438`, `FE0439`).
