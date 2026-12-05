# Pedantic Analyzers (`Ferrous.Pedantic`)

`Ferrous.Pedantic` brings Rust `clippy::pedantic` discipline to .NET (`FE0400`–`FE0446`) plus a one-line `<FerrousPedantic>true</FerrousPedantic>` MSBuild preset that elevates all `FE*` warnings (`FE0001`, `FE0200`–`FE0204`, `FE0300`–`FE0303`, `FE0400`–`FE0446`, `FE0500`–`FE0508`) to build errors. Test projects (`<IsTestProject>true</IsTestProject>`) automatically relax `FE0401`, `FE0406`, `FE0424`, `FE0426`, and `FE0445` (opt out with `<FerrousRelaxInTests>false</FerrousRelaxInTests>`).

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
| **`FE0406`** | Warning | No `.unwrap()` null bypass | Null-forgiving operator (`!`, `null!`, `default!`) bypassing `#nullable enable` (exempts `Expression<T>` / `IQueryable<T>` trees where `?.` is illegal; suggests `[MaybeNullWhen(false)]` for `Try*` `out` sentinels). |
| **`FE0407`** | Warning | No detached panic tasks | `async void` methods and lambdas. |
| **`FE0408`** | Warning | `unused_must_use` for Futures | Unawaited `Task` / `ValueTask` expression statements in sync or async code. |
| **`FE0409`** | Warning | Async blocking guard | Sync-over-async blocking (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, `Thread.Sleep`) inside `async` methods. |
| **`FE0410`** | Warning | Panic-free BCL guard | Calls to throwing BCL APIs (`int.Parse`, `First()`, `Single()`, `Dictionary[key]`, `Nullable<T>.Value`, `Convert.To*`) inside `[NoThrow]` or `Result`-returning methods. |
| **`FE0411`** | Warning | Explicit error handling | Empty `catch { }` / `catch (Exception) { }` blocks that swallow exceptions (exempts filtered `OperationCanceledException` catches and fallthrough-to-`throw`; supports opt-in `dotnet_diagnostic.FE0411.allow_commented = true`). |
| **`FE0412`** | Warning | `&T` vs `&mut T` copy guard | Hidden defensive struct copy when calling non-`readonly` members on `readonly` struct fields, `in` parameters, or `ref readonly` locals. |
| **`FE0413`** | Warning | Zero-alloc discipline | Heap `new`, array/collection-expression allocations, implicit `params` arrays (exempting `params ReadOnlySpan<T>`), struct boxing, capturing closures, instance method-group delegates, non-handler string interpolation, string concatenation, LINQ, interface/reference-enumerator `foreach`, `yield` iterators, allocating BCL methods (`ToArray`, `ToList`, `ToString`, `Task.FromResult`, `string.Split`/`Format`/`Join`), and `async Task`/unpooled `async ValueTask` (exempting `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]`) inside `[NoAlloc]` methods. |
| **`FE0414`** | Warning | Checked arithmetic | Unchecked integer `+`, `-`, `*` inside `[Checked]` scopes (suggests `checked(...)` or `CheckedMath.Checked*/Saturating*`). |
| **`FE0415`** | Warning | `clippy::cast_possible_truncation` | Unchecked lossy or sign-changing explicit numeric casts (`(int)longVal`, `(uint)intVal`, `(int)doubleVal`); recognizes `unchecked(...)`, `(uint)i < (uint)len` bounds checks, `BitOperations.*`, and provably in-range `Math.Min`/`Max`/`Clamp`/`%`/`&` expressions. |
| **`FE0416`** | Warning | `clippy::float_cmp` | Direct `==`/`!=` on `float`/`double` and floating-point `Dictionary` / `HashSet` keys. |
| **`FE0417`** | Warning | `clippy::undocumented_unsafe_blocks` | `unsafe` blocks or `Unsafe.*` / `MemoryMarshal.*` / `Marshal.*` calls missing a `// SAFETY:` comment, or overbroad `unsafe` modifiers on types/methods. |
| **`FE0418`** | Warning | `&T` deep immutability | Property/field/indexer setters or mutating collection calls on `[Immutable]` parameters, fields, or properties (and nested members). |
| **`FE0419`** | Warning | RAII drop-order leak guard | Locally created `ScopeGuard`, `IDisposable`, or `IAsyncDisposable` handles that may exit scope or early-return without being disposed (handles `using`, `await using`, `return`, `[Consuming]`, and `leaveOpen`). |
| **`FE0420`** | Warning | `clippy::indexing_slicing` | Unchecked `arr[i]` / `list[i]` / `span[i]` / `str[i]` indexing inside `[NoThrow]` or `Result`-returning methods (recognizes proven `for` loops, `if`/`&&` guards, `(uint)` range checks, and early-return guards). |
| **`FE0421`** | Warning | Inter-procedural `[NoThrow]` | Calling an internal/private helper that transitively throws inside a `[NoThrow]` or `Result`-returning method—reports the full shortest call chain (e.g., `Entry() -> Mid() -> ThrowLeaf()`) and attaches the leaf throw location in `AdditionalLocations`. |
| **`FE0422`** | Warning | Inter-procedural `[NoAlloc]` | Calling an internal/private helper that transitively allocates on the heap inside a `[NoAlloc]` method—reports the full shortest call chain plus allocation cause (e.g., `Commit() -> Append() -> FormatKey() (string interpolation)`) and attaches the leaf allocation location in `AdditionalLocations`. |
| **`FE0423`** | Warning | `clippy::large_enum_variant` | Oversized inline `[DiscriminatedUnion]` struct (> 8 inline payload fields across variants; suggests `abstract partial record` or boxing large payloads). |
| **`FE0424`** | Warning | `clippy::todo` | `throw new NotImplementedException()` stubs in production code (auto-relaxed in test projects). |
| **`FE0425`** | Warning | `clippy::needless_collect` | Needless `.ToList()`/`.ToArray()` before `.Count`/`.Length`/`.Any()`, or `.Count() > 0` instead of `.Any()`. |
| **`FE0426`** | Warning | `clippy::print_stdout` | Stray `Console.Write*` calls inside class libraries (`OutputType == Library`; auto-relaxed in test projects). |
| **`FE0427`** | Warning | `clippy::unnecessary_unwrap` | Calling `.Unwrap()` / `.UnwrapErr()` inside an `if (x.IsOk)` / `IsSome` / `IsErr` guard instead of `TryGetOk` / `TryGetValue` / `TryGetErr`. |
| **`FE0428`** | Warning | Immutable DTO guard | Exposing mutable collection properties (`List<T>`, `Dictionary<K, V>`, `HashSet<T>`, `T[]`, etc.) on externally visible `record` or `[Immutable]` types (`byte[]`/`char[]` opt-in via `dotnet_diagnostic.FE0428.include_byte_arrays = true`). |
| **`FE0429`** | Warning | Rust `TryFrom` for enums | Unchecked non-constant integer-to-`enum` casts on non-`[Flags]` enums without an `Enum.IsDefined` guard. |
| **`FE0430`** | Warning | Rust `E0597` / stack safety | Pinned `fixed` pointer escaping its block or `stackalloc` inside a loop. |
| **`FE0431`** | Warning | Rust `transmute` safety | Unsafe `Unsafe.As<TFrom, TTo>` or `MemoryMarshal.Cast` mixing reference/value types, managed structs, or unspecified struct layout. |
| **`FE0432`** | Warning | Panic-free division | Unguarded integer `/` or `%` by a potentially zero denominator inside `[NoThrow]`, `Result`-returning, or `[Checked]` scopes. |
| **`FE0433`** | Warning | `clippy::mutable_key_type` | `GetHashCode()` reading mutable fields or settable properties. |
| **`FE0434`** | Warning | Rust automatic `Drop` glue | Type owning locally instantiated `IDisposable`/`IAsyncDisposable` fields without implementing or calling `Dispose()`/`DisposeAsync()`. |
| **`FE0435`** | Disabled (opt-in) | `clippy::wildcard_enum_match_arm` | Wildcard `_ =>` or `default:` catch-all arm on `enum`, `[Closed]`/`closed`, or `[DiscriminatedUnion]` switches. |
| **`FE0436`** | Warning | `clippy::unconditional_recursion` | Method or property accessor that unconditionally calls itself without a base case. |
| **`FE0437`** | Warning | Zero-boxing hash keys | `struct` used as a `Dictionary`/`HashSet` key without implementing `IEquatable<T>`. |
| **`FE0438`** | Warning | Rust `E0597` pool safety | `IMemoryOwner<T>.Memory` or `MemoryHandle.Pointer` escaping its owning `using` scope (use-after-free / use-after-unpin). |
| **`FE0439`** | Warning | `ArrayPool<T>` lifecycle | Use-after-return (including derived `Span`/`Memory`), double-return, or unsliced 0-arg `.AsSpan()`/`.AsMemory()` on rented `ArrayPool<T>` buffers. |
| **`FE0440`** | Warning | `&[T]` immutability | `MemoryMarshal.AsMemory(ReadOnlyMemory<T>)` or `MemoryMarshal.GetReference(ReadOnlySpan<T>)` → `CreateSpan`/`Unsafe.AsRef` breaking read-only immutability. |
| **`FE0441`** | Warning | Inline buffer copy guard | Passing a C# 12+ `[InlineArray(N)]` struct (`N >= 4`) by value instead of `ref`/`in`/`Span<T>`. |
| **`FE0442`** | Warning | Unmanaged memory RAII | Leak, double-free, or use-after-free on `NativeMemory.Alloc*`, `Marshal.AllocHGlobal`/`AllocCoTaskMem`, or `GCHandle.Alloc`. |
| **`FE0443`** | Warning | Rust `format!` arity | Compile-time placeholder/argument arity, skipped-hole, and brace checks on `string.Format` and `ILogger.Log*` templates. |
| **`FE0444`** | Warning | Deterministic formatting | Culture-dependent `Parse`, `TryParse`, and `ToString` on numeric and date/time types without an explicit `IFormatProvider` (`CultureInfo.InvariantCulture`). |
| **`FE0445`** | Warning | Rust `chrono`/`jiff` clock | Ambient wall-clock reads (`DateTime.Now`, `DateTime.Today`, `DateTime.UtcNow`, `DateTimeOffset.Now`, `DateTimeOffset.UtcNow`) instead of injected `TimeProvider`. |
| **`FE0446`** | Warning | Rust `serde` AOT | Reflection-based `JsonSerializer.Serialize*`/`Deserialize*` calls omitting a source-generated `JsonTypeInfo<T>` or `JsonSerializerContext` (active when AOT/trim properties or `<FerrousPedantic>true</FerrousPedantic>` are enabled). |

### IDE Quick-Fixes (`Ferrous.CodeFixes`)

One-click IDE fixes are included for **25 diagnostics**: `FE0001`, `FE0301`, `FE0302`, `FE0400`, `FE0401`, `FE0403`, `FE0405`, `FE0406`, `FE0407`, `FE0408`, `FE0409`, `FE0410`, `FE0411`, `FE0412`, `FE0414`, `FE0415`, `FE0416`, `FE0417`, `FE0419`, `FE0420`, `FE0425`, `FE0427`, `FE0428`, `FE0501`, and `FE0503`.

---

## Strict Preset

Add `<FerrousPedantic>true</FerrousPedantic>` to your `.csproj` or `Directory.Build.props` to elevate all `FE*` warnings to build errors:

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```
