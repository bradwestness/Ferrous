# Ferrous.Annotations

Roslyn diagnostic analyzer (**`FE0001`**) enforcing `[MustUse]` on methods, constructors, types (including `Result<T, TError>`, `Option<T>`, and `ScopeGuard`), and `await`ed `Task<T>` / `ValueTask<T>` return values—equivalent to Rust's `#[must_use]` lint.

## Installation

```bash
dotnet add package Ferrous.Annotations
```

## Quick Example

```csharp
using Ferrous;

[MustUse("Inspect the error code.")]
int Save() => 0;

Save();     // warning FE0001: Value of 'Save()' must be used: Inspect the error code.
_ = Save(); // OK (explicit discard)
```

See the [MustUse Analyzer Guide](https://github.com/bradwestness/Ferrous/wiki/MustUse-Analyzer) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
