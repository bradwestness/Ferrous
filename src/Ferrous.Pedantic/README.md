# Ferrous.Pedantic

Clippy-style pedantic Roslyn analyzers (`FE0400`–`FE0404`) for .NET, plus an opt-in `<FerrousPedantic>true</FerrousPedantic>` MSBuild preset elevating all `FE*` warnings to build errors.

## Rules

| ID | Default | Description |
| :--- | :---: | :--- |
| **`FE0400`** | Warning | Non-exhaustive `switch` on an `enum` (even with `_ =>` on `[Exhaustive]` enums). |
| **`FE0401`** | Warning | `.Unwrap()` / `.Expect()` called on `Result<T, TError>` or `Option<T>` (`clippy::unwrap_used`). |
| **`FE0402`** | Warning | `throw` inside a `[NoThrow]` or `Result<T, TError>`-returning method (`clippy::panic_in_result_fn`). |
| **`FE0403`** | Warning | Capturing closure passed to `ScopeGuard.Defer(Action)` (suggests zero-alloc `ScopeGuard.Defer(state, static s => ...)`). |
| **`FE0404`** | Error | Uninitialized `default` or parameterless `new()` of `Result<T, TError>` or `[DiscriminatedUnion]` structs. |

## Enabling Strict Mode

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```

See the [Pedantic Analyzers Guide](https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
