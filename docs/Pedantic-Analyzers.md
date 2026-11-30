# Pedantic Analyzers (`Ferrous.Pedantic`)

`Ferrous.Pedantic` brings Rust `clippy::pedantic` discipline to .NET (`FE0400`–`FE0409`) plus a one-line `<FerrousPedantic>true</FerrousPedantic>` MSBuild preset that elevates all `FE*` warnings (`FE0001`, `FE0200`–`FE0203`, `FE0300`–`FE0303`, `FE0400`–`FE0409`, `FE0500`–`FE0501`) to build errors.

---

## What `Ferrous.Pedantic` Catches Over Vanilla .NET

### 1. Eliminating `NullReferenceException` Loopholes (`FE0406`)
Even with `<Nullable>enable</Nullable>`, a single `!` (`user!`, `null!`, `default!`) disables the compiler's null check and reintroduces `NullReferenceException`—just like `.unwrap()` in Rust. `FE0406` bans `!` so nullability must be handled via pattern matching, guards, or `Option<T>`.

### 2. Closing C#'s Async Footguns (`FE0407`, `FE0408`, `FE0409`)
- **`async void` (`FE0407`):** Unhandled exceptions in `async void` methods or `list.ForEach(async x => ...)` lambdas crash the entire process instead of faulting a `Task`.
- **Unawaited `Task`/`ValueTask` (`FE0408`):** C#'s built-in `CS4014` *only* fires inside `async` methods—calling `SendEmailAsync()` inside a synchronous controller/handler silently drops exceptions. `FE0408` catches unawaited `Task`/`ValueTask` statements everywhere.
- **Sync-over-Async (`FE0409`):** Calling `.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, or `Thread.Sleep(...)` inside an `async` method risks thread-pool starvation and deadlocks.

### 3. Preventing Uninitialized Structs (`[NoDefault]` — `FE0404`)
In C#, every `struct` implicitly has a zero-initialized `default` value—even when zero is illegal (e.g., `Result<T, TError>`, `[DiscriminatedUnion]`, `NonZeroUserId`). Marking a struct `[NoDefault]` causes `FE0404` to reject `default`, parameterless `new()`, and uninitialized `new T[n]` arrays at compile time.

### 4. Exhaustive `enum` Switches (`FE0400`) & Safe Locking (`FE0405`)
- Adding a new member to an `enum` won't silently fall through a `switch`; with `[Exhaustive]`, even `_ =>` catch-alls are flagged until every member is explicitly handled.
- `FE0405` flags `lock (this)`, `lock (typeof(...))`, and `lock ("literal")` (which deadlock across unrelated components), recommending a private `System.Threading.Lock` or data-owning `Mutex<T>`.

---

## Diagnostics Reference

| ID | Default | Rust / Clippy Equivalent | Description |
| :--- | :---: | :--- | :--- |
| **`FE0400`** | Warning | `exhaustive_enums` | Non-exhaustive `switch` on an `enum` (even with `_ =>` on `[Exhaustive]` enums) or `[Closed]` / C# 15 `closed` (`IsClosedTypeAttribute`) `abstract` class/record hierarchy. |
| **`FE0401`** | Warning | `clippy::unwrap_used` | `.Unwrap()`, `.UnwrapErr()`, `.Expect()`, `.ExpectErr()` on `Result<T, TError>` / `Option<T>`. |
| **`FE0402`** | Warning | `clippy::panic_in_result_fn` | `throw` inside `[NoThrow]` or `Result<T, TError>`-returning methods. |
| **`FE0403`** | Warning | Zero-alloc closure lint | Capturing lambda passed to `ScopeGuard.Defer(Action)` (suggests `ScopeGuard.Defer(state, static s => ...)`). |
| **`FE0404`** | Error | Uninitialized struct guard | `default`, parameterless `new()`, or uninitialized `new T[n]` on `Result<T, TError>`, `[DiscriminatedUnion]`, or `[NoDefault]` structs. |
| **`FE0405`** | Warning | Safe lock target lint | `lock (this)`, `lock (typeof(...))`, or `lock ("literal")` instead of `Lock` / `Mutex<T>`. |
| **`FE0406`** | Warning | No `.unwrap()` null bypass | Null-forgiving operator (`!`, `null!`, `default!`) bypassing `#nullable enable`. |
| **`FE0407`** | Warning | No detached panic tasks | `async void` methods and lambdas. |
| **`FE0408`** | Warning | `unused_must_use` for Futures | Unawaited `Task` / `ValueTask` expression statements in sync or async code. |
| **`FE0409`** | Warning | Async blocking guard | Sync-over-async blocking (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, `Thread.Sleep`) inside `async` methods. |
| **`FE0410`** | Warning | Panic-free BCL guard | Calls to throwing BCL APIs (`int.Parse`, `First()`, `Single()`, `Dictionary[key]`, `Nullable<T>.Value`, `Convert.To*`) inside `[NoThrow]` or `Result`-returning methods. |
| **`FE0411`** | Warning | Explicit error handling | Empty `catch { }` / `catch (Exception) { }` blocks that swallow exceptions. |
| **`FE0412`** | Warning | `&T` vs `&mut T` copy guard | Hidden defensive struct copy when calling non-`readonly` members on `readonly` struct fields, `in` parameters, or `ref readonly` locals. |
| **`FE0413`** | Warning | Zero-alloc discipline | Heap `new`, array creation, implicit `params` arrays, struct boxing, or capturing closures inside `[NoAlloc]` methods. |
| **`FE0414`** | Warning | Checked arithmetic | Unchecked integer `+`, `-`, `*` inside `[Checked]` scopes (suggests `checked(...)` or `CheckedMath.Checked*/Saturating*`). |
| **`FE0415`** | Warning | `clippy::cast_possible_truncation` | Unchecked lossy or sign-changing explicit numeric casts (`(int)longVal`, `(uint)intVal`, `(int)doubleVal`). |
| **`FE0416`** | Warning | `clippy::float_cmp` | Direct `==`/`!=` on `float`/`double` and floating-point `Dictionary` / `HashSet` keys. |
| **`FE0417`** | Warning | `clippy::undocumented_unsafe_blocks` | `unsafe` blocks or `Unsafe.*` / `MemoryMarshal.*` / `Marshal.*` calls missing a `// SAFETY:` comment, or overbroad `unsafe` modifiers on types/methods. |
| **`FE0418`** | Warning | `&T` deep immutability | Property/field/indexer setters or mutating collection calls on `[Immutable]` parameters, fields, or properties (and nested members). |
| **`FE0419`** | Warning | RAII drop-order leak guard | Locally created `ScopeGuard` or `IDisposable` handles that may exit scope or early-return without being disposed (handles `using`, `return`, `[Consuming]`, and `leaveOpen`). |

---

## Strict Preset

Add `<FerrousPedantic>true</FerrousPedantic>` to your `.csproj` or `Directory.Build.props` to elevate all `FE*` warnings to build errors:

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```
