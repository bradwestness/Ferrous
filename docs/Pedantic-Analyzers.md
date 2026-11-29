# Pedantic Analyzers (`Ferrous.Pedantic`)

`Ferrous.Pedantic` brings Clippy's `pedantic` mindset to .NET with five Rust-inspired Roslyn lints (`FE0400`–`FE0404`) and a one-line `<FerrousPedantic>true</FerrousPedantic>` strict preset.

## Diagnostics

| ID | Default | Rust / Clippy Equivalent | Description |
| :--- | :---: | :--- | :--- |
| **`FE0400`** | Warning | `exhaustive_enums` | Flags `enum` `switch` expressions/statements missing members (and flags `_ =>` catch-alls on `[Exhaustive]` enums). |
| **`FE0401`** | Warning | `clippy::unwrap_used` | Flags `.Unwrap()`, `.UnwrapErr()`, `.Expect()`, `.ExpectErr()` on `Result<T, TError>` / `Option<T>`. |
| **`FE0402`** | Warning | `clippy::panic_in_result_fn` | Flags `throw` inside `[NoThrow]` or `Result<T, TError>`-returning methods. |
| **`FE0403`** | Warning | Zero-alloc closure lint | Flags capturing lambdas in `ScopeGuard.Defer(() => ...)`, recommending `ScopeGuard.Defer(state, static s => ...)`. |
| **`FE0404`** | Error | Uninitialized sentinel guard | Catches `default` or parameterless `new()` of `Result<T, TError>` or `[DiscriminatedUnion]` structs at compile time. |

## Strict Preset

Add `<FerrousPedantic>true</FerrousPedantic>` to your `.csproj` or `Directory.Build.props` to elevate all `FE*` warnings (`FE0001`, `FE0301`, `FE0302`, `FE0400`–`FE0404`) to build errors:

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```
