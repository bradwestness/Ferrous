# Ferrous Roadmap

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.2.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (1.3 — Fearless Concurrency & Linear Safety)

- **Data-Owning `Mutex<T>` & `Send`/`Sync` Concurrency Checks (`Ferrous.Concurrency`):**
  - `Mutex<T>` (backed by `System.Threading.Lock`) + stack-allocated `ref struct MutexGuard<T>` so protected state can only be accessed while holding the lock.
  - `[ThreadConfined]` (`!Send`) analyzer (`FE0500`) flagging captures of thread-unsafe types (such as `DbContext`, `List<T>`, `Dictionary<K, V>`, or `[ThreadConfined]` types) across `Task.Run`, `Parallel.ForEach`, or `ThreadPool.QueueUserWorkItem`.
- **Borrowing / Exclusivity Lints (`[Borrow]` / `[BorrowMut]` — `FE0202` in `Ferrous.Ownership`):**
  - Compile-time aliasing-XOR-mutability checks flagging simultaneous mutable + shared/mutable borrows of the same local or alias in a single invocation (e.g., `Swap(ref x, ref x)` or `Copy(mutBuf, mutBuf)`).
- **Generalized `[NoDefault]` Struct Enforcement (`FE0404` in `Ferrous.Pedantic`):**
  - Extend `FE0404` to any user struct annotated with `[NoDefault]`, catching `default`, parameterless `new()`, and uninitialized struct fields/arrays at compile time.
- **Linear Typestate Completeness (`[TerminalState]` — `FE0303` in `Ferrous.States`):**
  - `[TerminalState]` marker + CFG leak detection warning when a non-terminal `[Typestate]` local falls out of scope without transitioning (`[ConsumesSelf]`), being consumed (`[Consuming]`), or being returned.
- **Tooling & Pedantic Sync for `1.3`:**
  - `dotnet fe graph`: render `[TerminalState]` end transitions (`State --> [*]`) and flag non-terminal dead-end states alongside unreachable states.
  - `Ferrous.Pedantic`: add `FE0405` (flagging `lock (this)`, `lock (typeof(...))`, and `lock ("literal")` in favor of `Mutex<T>` / `Lock`) and sync `FE0202`/`FE0303`/`FE0405`/`FE0500` into `Ferrous.Pedantic.globalconfig` and `dotnet fe init`.

## Next (1.4 — Newtypes, IDE Fixes, Resource Safety & Serialization)

- **Drop-Order / Resource Leak Analyzer:**
  - Pair `Ferrous.Guard` and `IDisposable` with CFG liveness to catch un-disposed `ScopeGuard` or linear handles on early-return paths (handling ownership transfer and `leaveOpen` patterns cleanly).
- **Zero-Overhead `[Newtype]` Source Generator:**
  - Incremental generator for `[Newtype]` `readonly partial struct` wrappers (e.g., `UserId(Guid)`, `OrderId(Guid)`) emitting `IEquatable<T>`, `IComparable<T>`, `IParsable<T>`, `ISpanFormattable`, `[NoDefault]`, and NativeAOT-safe `System.Text.Json` converters.
- **Deep Immutability Enforcement (`[Immutable]`):**
  - Roslyn analyzer enforcing deep immutability on `[Immutable]` parameters and fields—flagging property setters and mutating calls (e.g., `.Add()`, `.Clear()`) to approximate Rust's `&T` vs `&mut T`.
- **Explicit Overflow Safety (`[Checked]` & Checked/Saturating Arithmetic):**
  - Analyzer flagging unchecked integer arithmetic inside `[Checked]` scopes, plus zero-allocation `CheckedAdd` / `SaturatingSub` helpers returning `Option<T>`.
- **Expanded `Ferrous.CodeFixes`:**
  - Quick-fixes for `FE0400` (scaffold missing `enum` `switch` arms), `FE0401` (rewrite `.Unwrap()` to `.Match(...)` / `.UnwrapOr(...)`), and `FE0403` (convert capturing `ScopeGuard.Defer(() => ...)` to `ScopeGuard.Defer(state, static s => ...)`).
- **Deeper `dotnet fe` CLI & Pedantic Sync for `1.4`:**
  - `dotnet fe expand`: expand `[Newtype]` generated structs and source-generated `System.Text.Json` converters alongside `[DiscriminatedUnion]` output.
  - `dotnet fe audit --packages`: integrate vulnerable/deprecated transitive NuGet checks and optional SPDX license allowlists (`cargo deny`-style).
  - `dotnet fe graph --write`: update embedded Mermaid state diagrams in Markdown docs or XML comments directly.
  - `Ferrous.Pedantic` & `dotnet fe init`: sync all new `1.4` diagnostic IDs (resource-leak, `[Immutable]` mutation, and `[Checked]` overflow rules) into `Ferrous.Pedantic.globalconfig` and `dotnet fe init`.
- **`System.Text.Json` Support for `[DiscriminatedUnion]`:**
  - Optional source-generated NativeAOT-safe `JsonConverter<T>` emission for `[DiscriminatedUnion]` structs and `abstract partial record` unions (externally tagged or discriminator-tagged).

## Later (2.0+ — Deeper Static Analysis & Refined Types)

- **Cross-Method / Inter-Procedural Ownership Summaries:**
  - Propagate ownership and borrow contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.
- **Refined Value Primitives (`NonZero<T>`, `NonEmptyString`, `Bounded<T>`):**
  - Zero-allocation `readonly struct` wrappers with smart constructors returning `Option<T>` / `Result<T, TError>`.
- **Next-Gen C# Union Evolution:**
  - Track evolving .NET / C# union proposals and keep `Ferrous.Unions` and `Ferrous.Results` aligned with zero-boxing native compiler protocols.
