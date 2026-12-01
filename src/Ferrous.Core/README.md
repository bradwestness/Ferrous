# Ferrous.Core

Shared attribute contracts for the [Ferrous](https://ferrous.westness.cc/) package family:

- `[MustUse]` — marks methods, constructors, or types whose values must not be silently ignored (enforced by `Ferrous.Annotations`).
- `[DiscriminatedUnion]` / `[Newtype]` / `[TypedBuilder]` / `[TryFromEnum]` / `[Instrument]` — Rust-style derive attributes for zero-boxing unions, validated newtypes, typestate builders, zero-alloc enum `TryFrom`, and `ActivitySource` spans (powered by `Ferrous.Unions`).
- `[Consuming]` / `[ConsumesSelf]` / `[Borrow]` / `[BorrowMut]` — affine ownership, move-semantics, and borrowing markers (enforced by `Ferrous.Ownership`).
- `[Typestate]` — linear state-machine marker for entry and transition states (enforced by `Ferrous.States`).
- `[ThreadConfined]` / `[NoDefault]` / `[NoAlloc]` / `[NoThrow]` / `[Checked]` / `[Closed]` / `[Immutable]` — compile-time safety contracts enforced by `Ferrous.Pedantic` and `Ferrous.Concurrency.Analyzers`.
- `FerrousDiagnostics` — named `const string` constants for all 70 Ferrous diagnostic IDs (`FE0001`–`FE0508`) for use in `CompileAssert` and `[SuppressMessage]`.

## Installation

```bash
dotnet add package Ferrous.Core
```

Or install the full suite via the metapackage:

```bash
dotnet add package Ferrous
```

See the [ferrous.westness.cc](https://ferrous.westness.cc/) and [Wiki](https://github.com/bradwestness/Ferrous/wiki) for full documentation.
