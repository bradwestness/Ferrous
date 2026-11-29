# Ferrous.Core

Shared attribute contracts for the [Ferrous](https://github.com/bradwestness/Ferrous) package family:

- `[MustUse]` — marks methods, constructors, or types whose values must not be silently ignored (enforced by `Ferrous.Annotations`).
- `[DiscriminatedUnion]` — marks a `partial struct` for zero-boxing tagged union code generation (powered by `Ferrous.Unions`).
- `[Consuming]` / `[ConsumesSelf]` — ownership and typestate transition markers (enforced by Phase 3 analyzers).

## Installation

```bash
dotnet add package Ferrous.Core
```

Or install the full suite via the metapackage:

```bash
dotnet add package Ferrous
```

See the [Ferrous Repository](https://github.com/bradwestness/Ferrous) and [Wiki](https://github.com/bradwestness/Ferrous/wiki) for full documentation.
