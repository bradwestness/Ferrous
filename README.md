# Ferrous

Rust quality-of-life primitives, Roslyn source generators, and static analyzers for .NET.

`Ferrous` brings Rust's zero-allocation RAII patterns, `Result<T, E>` / `Option<T>`, zero-boxing discriminated unions (with seamless `.NET 10` polyfill → `.NET 11` native `[Union]` light-up), `#[must_use]` diagnostics, and affine ownership / typestate verification to C#.

## Packages

Install everything at once via the metapackage:

```bash
dotnet add package Ferrous
```

Or pick individual packages a la carte:

| Package | Phase | Status | Description |
| :--- | :---: | :---: | :--- |
| **`Ferrous`** | Meta | Scaffolded | Metapackage pulling in all runtime libraries, generators, and analyzers |
| **`Ferrous.Core`** | 1 | Implemented | Shared attributes (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`) |
| **`Ferrous.Guard`** | 1 | Implemented | Zero-allocation `ref struct` scope guards (`Guard.Defer(...)`) |
| **`Ferrous.Results`** | 1 | Implemented | Allocation-free `Result<T, E>` and `Option<T>` with `.NET 11` `[Union]` light-up |
| **`Ferrous.Unions`** | 2 | Implemented | `IIncrementalGenerator` for zero-boxing discriminated unions (with automatic `.NET 11+` `[Union]` light-up) |
| **`Ferrous.Annotations`** | 2 | Implemented | Roslyn analyzer (`FE0001`) enforcing `[MustUse]` on methods, constructors, and types |
| **`Ferrous.Ownership`** | 3 | Planned | CFG-based Roslyn analyzer enforcing move semantics (`[Consuming]`) |
| **`Ferrous.States`** | 3 | Planned | Typestate protocol verification (`[ConsumesSelf]`) |

## Quick Examples (Phase 1)

### Scope Guards (`Ferrous.Guard`)

```csharp
using Ferrous.Guard;

// Allocation-free with explicit state (no closure allocation)
using var guard = ScopeGuard.Defer(resource, static r => r.Release());

// Or dismiss if an operation succeeds (commit/rollback pattern)
using var rollback = ScopeGuard.Defer(tx, static t => t.Rollback());
tx.Commit();
rollback.Dismiss();
```

### Results & Options (`Ferrous.Results`)

```csharp
using Ferrous.Results;

Result<int, string> ParsePort(string input) =>
    int.TryParse(input, out var port) && port is > 0 and <= 65535
        ? Result<int, string>.Ok(port)
        : Result<int, string>.Err($"Invalid port: {input}");

var message = ParsePort("8080")
    .Map(p => p + 1)
    .Match(
        onOk: p => $"Listening on {p}",
        onErr: err => $"Error: {err}");
```

## Target Frameworks

- Runtime packages target `net10.0` and `net11.0` (with `.NET 11` lighting up native C# 15 union integration where available).
- Roslyn generators and analyzers (Phases 2 & 3) will target `netstandard2.0` per Roslyn host requirements.

## Building & Testing

```bash
dotnet build
dotnet test
```

See [ROADMAP.md](https://github.com/bradwestness/Ferrous/blob/main/ROADMAP.md) for the full 3-phase design and implementation plan, and the [Wiki](https://github.com/bradwestness/Ferrous/wiki) for detailed guides.
