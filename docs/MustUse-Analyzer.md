# `[MustUse]` Analyzer (`Ferrous.Annotations`)

`Ferrous.Annotations` ships Roslyn diagnostic **`FE0001`**, equivalent to Rust's `#[must_use]` lint.

## What Triggers `FE0001`

1. Calling a method or constructor annotated with `[MustUse]` without consuming the return value:
   ```csharp
   [MustUse("Inspect the error code.")]
   int Save() => 0;

   Save();
   // warning FE0001: unused value of 'Save()' that must be used (note: Inspect the error code.);
   //   help: assign it to a variable or explicitly discard it with '_ = ...'
   ```
2. Ignoring a return value whose **type** is annotated with `[MustUse]`—including `Result<T, TError>`, `Option<T>`, and `ScopeGuard`:
   ```csharp
   ParsePort("8080");                // warning FE0001
   ScopeGuard.Defer(() => Cleanup()); // warning FE0001 (forgot `using var`)
   ```
3. `await`ing a `Task<T>` or `ValueTask<T>` whose unwrapped `T` is `[MustUse]` without using the result:
   ```csharp
   await FetchResultAsync(); // warning FE0001
   ```

## Opting Out Explicitly

Use a C# discard (`_ = ...`) to intentionally ignore a `[MustUse]` value, matching Rust's `let _ = ...`:

```csharp
_ = Save(); // OK
```
