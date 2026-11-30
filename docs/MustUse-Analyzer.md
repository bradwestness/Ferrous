# `[MustUse]` Analyzer (`Ferrous.Annotations`)

> **What is `[MustUse]`?** In C#, you can call a method returning an error code, `Result`, or lock guard and accidentally ignore the return value. `[MustUse]` (Rust's `#[must_use]`) tells the compiler that silently dropping that return value is a bug unless explicitly discarded with `_ = ...`. *(New to Rust terminology? See [[Rust Concepts for C# Developers|Concepts-Glossary]].)*

`Ferrous.Annotations` ships Roslyn diagnostic **`FE0001`**, equivalent to Rust's `#[must_use]` lint—turning silently ignored return values into compile-time warnings (or errors under `<FerrousPedantic>true</FerrousPedantic>`).

---

## Why `[MustUse]` Matters

Vanilla .NET lets you call any non-`void` method and silently drop its return value, which makes it easy to ignore errors, leak guards, or drop the result of an immutable fluent call:

```csharp
// Vanilla C#: all three compile silently
SaveOrder(order);             // Returns Result<Receipt, Error> — failure silently ignored
mutex.Lock();                 // Returns MutexGuard<T> — lock immediately leaked
builder.WithTimeout(timeout); // Returns a NEW immutable builder — timeout silently lost
```

Annotate either the **method** or the **type** with `[MustUse("...")]` (`Result<T, TError>`, `Option<T>`, `ScopeGuard`, `MutexGuard<T>`, and `AsyncMutexGuard<T>` already carry `[MustUse]` out of the box):

```csharp
using Ferrous;

[MustUse("WithTimeout returns a new immutable builder; assign the result.")]
public RequestBuilder WithTimeout(TimeSpan timeout) => this with { Timeout = timeout };

builder.WithTimeout(TimeSpan.FromSeconds(5));
// warning FE0001: unused value of 'WithTimeout()' that must be used
//   (note: WithTimeout returns a new immutable builder; assign the result.);
//   help: assign it to a variable or explicitly discard it with '_ = ...'
```

`FE0001` also unwraps `await`:

```csharp
await FetchResultAsync(); // warning FE0001 because Task<Result<T, E>> unwraps to [MustUse] Result<T, E>
```

### Intentional Opt-Out

When you genuinely want to discard a `[MustUse]` value, make it explicit with `_ = ...` (matching Rust's `let _ = ...`; `Ferrous.CodeFixes` provides a one-click IDE quick-fix):

```csharp
_ = SaveOrder(order); // OK
```
