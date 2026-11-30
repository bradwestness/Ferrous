# Ferrous Roadmap

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.3.3`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (1.4 — Panic-Free, Zero-Alloc & Type-Safety Analyzers)

- **Panic-Free `[NoThrow]` / `Result` Enforcement (`Ferrous.Pedantic`):**
  - Flag calls to curated throwing BCL APIs (`int.Parse`, `Enumerable.First`/`Single`/`Last`, `Dictionary[key]`, `Nullable<T>.Value`, `Convert.To*`) inside `[NoThrow]` or `Result<T, TError>`-returning methods, suggesting `TryParse`, `TryGetValue`, or `Option`-returning alternatives.
  - Flag empty `catch { }` blocks and broad `catch (Exception)` handlers that swallow failures instead of rethrowing or returning `Result.Err`.
- **Zero-Alloc & Struct Integrity Analyzers (`Ferrous.Pedantic`):**
  - Hidden defensive struct copy detection: flag calls to non-`readonly` members on `readonly` struct fields, `in` parameters, or `ref readonly` locals.
  - `[NoAlloc]` analyzer: flag implicit struct boxing, closure heap captures, and implicit `params` array allocations inside `[NoAlloc]` methods (generalizing `FE0403`).
- **Numeric, Equality & Pattern Exhaustiveness (`Ferrous.Pedantic`):**
  - Lossy / sign-changing cast lints (`(int)longVal`, `(uint)intVal`, `(int)doubleVal`) paired with explicit `[Checked]` overflow scopes and zero-allocation `CheckedAdd` / `SaturatingSub` helpers returning `Option<T>`.
  - Float equality & hash-key lints flagging `==`/`!=` on `float`/`double` and floating-point `Dictionary` / `HashSet` keys (`clippy::float_cmp`).
  - Exhaustive `switch` enforcement on sealed `abstract record` / `[Closed]` class hierarchies (extending `FE0400` beyond `enum`s).
- **`unsafe` & Lock-Across-`await` Discipline:**
  - Require `// SAFETY:` justification comments on `unsafe` blocks and `Unsafe.*` / `MemoryMarshal.*` / `Marshal.*` calls, and flag overbroad `unsafe` modifiers on whole types/methods (`clippy::undocumented_unsafe_blocks`).
  - CFG check in `Ferrous.Concurrency.Analyzers` flagging `SemaphoreSlim`, `ReaderWriterLockSlim`, or `Monitor` locks held across `await` points (`clippy::await_holding_lock`).
- **Expanded `Ferrous.CodeFixes` & Sync for `1.4`:**
  - Quick-fixes for `FE0400` (scaffold missing `enum` / `[Closed]` `switch` arms), `FE0401` (rewrite `.Unwrap()` to `.Match(...)` / `.UnwrapOr(...)`), and `FE0403` (convert capturing `ScopeGuard.Defer(() => ...)` to `ScopeGuard.Defer(state, static s => ...)`).
  - Sync all new `1.4` diagnostic IDs into `Ferrous.Pedantic.globalconfig` and `dotnet fe init`.

## Next (1.5 — Newtypes, Serialization, Resource Safety & Deep Immutability)

- **Zero-Overhead `[Newtype]` Source Generator:**
  - Incremental generator for `[Newtype]` `readonly partial struct` wrappers (e.g., `UserId(Guid)`, `OrderId(Guid)`) emitting `IEquatable<T>`, `IComparable<T>`, `IParsable<T>`, `ISpanFormattable`, `[NoDefault]`, and NativeAOT-safe `System.Text.Json` converters.
- **`System.Text.Json` Support for `[DiscriminatedUnion]`:**
  - Optional source-generated NativeAOT-safe `JsonConverter<T>` emission for `[DiscriminatedUnion]` structs and `abstract partial record` unions (externally tagged or discriminator-tagged).
- **Drop-Order / Resource Leak Analyzer:**
  - Pair `Ferrous.Guard` and `IDisposable` with CFG liveness to catch un-disposed `ScopeGuard` or linear handles on early-return paths (handling ownership transfer and `leaveOpen` patterns cleanly).
- **Deep Immutability Enforcement (`[Immutable]`):**
  - Roslyn analyzer enforcing deep immutability on `[Immutable]` parameters and fields—flagging property setters and mutating calls (e.g., `.Add()`, `.Clear()`) to approximate Rust's `&T` vs `&mut T`.
- **Deeper `dotnet fe` CLI & Pedantic Sync for `1.5`:**
  - `dotnet fe expand`: expand `[Newtype]` generated structs and source-generated `System.Text.Json` converters alongside `[DiscriminatedUnion]` output.
  - `dotnet fe audit --packages`: integrate vulnerable/deprecated transitive NuGet checks and optional SPDX license allowlists (`cargo deny`-style).
  - `dotnet fe graph --write`: update embedded Mermaid state diagrams in Markdown docs or XML comments directly.
  - Sync all new `1.5` diagnostic IDs into `Ferrous.Pedantic.globalconfig` and `dotnet fe init`.

## Later (2.0+ — Deeper Static Analysis & Refined Types)

- **Cross-Method / Inter-Procedural Summaries:**
  - Propagate ownership, borrow, `[NoThrow]`, and `[NoAlloc]` contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.
- **Bounds-Aware Indexing Safety (`clippy::indexing_slicing`):**
  - Flag unchecked `arr[i]` / `list[i]` / `span[i]` indexing inside `[NoThrow]` / strict scopes while recognizing proven loop and length guards.
- **Refined Value Primitives (`NonZero<T>`, `NonEmptyString`, `Bounded<T>`):**
  - Zero-allocation `readonly struct` wrappers with smart constructors returning `Option<T>` / `Result<T, TError>`.
- **Next-Gen C# Union Evolution:**
  - Track evolving .NET / C# union proposals and keep `Ferrous.Unions` and `Ferrous.Results` aligned with zero-boxing native compiler protocols.
