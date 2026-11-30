# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.5.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (1.6 — Refined Types, `thiserror`-Style Errors & Concurrency Primitives)

- **Refined Value Primitives (`Ferrous.Results` + `[Newtype]` Validation):**
  - Zero-allocation `readonly struct` primitives: `NonZero<T>`, `NonEmptyString`, and `NonEmptyList<T>` with `[NoDefault]` and smart constructors returning `Option<T>` / `Result<T, TError>`.
  - Smart-constructor validation hooks on `[Newtype]` (e.g., `static partial Result<TInner, TError> Validate(...)`) generating `TryCreate(...)` returning `Result<TNewtype, TError>`.
- **`thiserror`-Style Error Unions & Safe Indexing Extensions:**
  - Extend `[DiscriminatedUnion]` with `[ErrorMessage("...")]` formatting and automatic `From` / conversion operators for ergonomic error composition across `Result<T, TError>` pipelines.
  - Safe `.Get(index)` / `.Get(key)` extension methods returning `Option<T>` for `T[]`, `ReadOnlySpan<T>`, `List<T>`, `IReadOnlyList<T>`, and `IReadOnlyDictionary<K, V>`.
- **Expanded Data-Owning Concurrency (`Ferrous.Concurrency`):**
  - `RwLock<T>` (`ref struct ReadGuard<T>` / `WriteGuard<T>`) and `AsyncRwLock<T>` (compiled with `.NET 11` `runtime-async=on`).
  - `OnceLock<T>` / `LazyLock<T>` for thread-safe one-time initialization without mutable `static` fields (`FE0501`).
  - Split-capability typed channels (`Sender<T>` / `Receiver<T>`) with `[Consuming]` close/handoff semantics.
- **Expanded IDE Quick-Fixes & Test Relaxation (`Ferrous.CodeFixes` + `Ferrous.Pedantic`):**
  - Quick-fixes for `FE0408` (insert `await` or `_ =`), `FE0410` (`int.Parse` → `int.TryParse`, `Dictionary[k]` → `TryGetValue`), and `FE0419` (convert `var` to `using var`).
  - Automatic `<IsTestProject>true</IsTestProject>` relaxation for `FE0401` (`.Unwrap()`/`.Expect()`) and `FE0406` (`!`) in `Ferrous.Pedantic.props` (`cfg_attr(test, allow(clippy::unwrap_used))`).

## Next (1.7 — Rust-Grade Testing, `rustdoc` Site Builder & Supply-Chain Tooling)

- **`Ferrous.Testing` (`trybuild` + Assertions + Zero-Alloc Checks):**
  - `CompileAssert.Fails(code, "FE0200")` / `CompileAssert.Succeeds(code)` for 3-line compile-fail testing of `[Typestate]`, `[Consuming]`, `[BorrowMut]`, `[NoDefault]`, and `[Closed]` APIs.
  - Framework-agnostic `Result` / `Option` assertions (`AssertOk()`, `AssertErr()`, `AssertSome()`, `AssertNone()`) compatible with xUnit, NUnit, MSTest, and TUnit.
  - `AllocAssert.Zero(() => ...)` using `GC.GetAllocatedBytesForCurrentThread()` as a unit-test companion to `[NoAlloc]`.
- **Executable Doc-Tests (`dotnet fe doctest` & `dotnet fe test`):**
  - Extract, compile, and execute `/// <example><code>` XML doc blocks and fenced ` ```csharp ` blocks in Markdown docs (supporting `// no_run` and `// compile_fail(FE...)`), plus a unified `dotnet fe test` command.
- **Zero-Config `rustdoc`-Style API Docs Builder (`dotnet fe doc`):**
  - `dotnet fe doc [dir] [--output <dir>] [--open]` generating a clean, searchable static HTML API docs site directly from Roslyn symbols and `///` XML comments—automatically rendering `[DiscriminatedUnion]` variants, `[Newtype]` wrappers, and embedded Mermaid `[Typestate]` graphs with zero DocFX boilerplate.
- **Supply-Chain, SemVer & AOT Hygiene (`dotnet fe audit` + Scaffolding):**
  - Integrate CVE/deprecation checks (`dotnet list package --vulnerable --deprecated`), lockfile verification (`RestorePackagesWithLockFile`), built-in SemVer API validation (`EnablePackageValidation`), and `--aot` readiness checks.
  - `dotnet new ferrous` project template pre-wired with `Directory.Build.props`, Central Package Management, lockfile, and `<FerrousPedantic>true</FerrousPedantic>`.

## Later (2.0+ — Deep Flow Analysis, Course & Next-Gen .NET Alignment)

- **Bounds-Aware Indexing Safety (`clippy::indexing_slicing`):**
  - Flag unchecked `arr[i]` / `list[i]` / `span[i]` indexing inside `[NoThrow]` / strict scopes while recognizing proven loop (`0 <= i < len`) and length guards, suggesting `.Get(i)` returning `Option<T>`.
- **Cross-Method / Inter-Procedural Summaries:**
  - Propagate ownership (`[Consuming]`), borrow (`[Borrow]`/`[BorrowMut]`), `[NoThrow]`, and `[NoAlloc]` contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.
- **"Ferrous Music Store" Hands-On Course & Companion Repo:**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`ScopeGuard`, and `<FerrousPedantic>true</FerrousPedantic>`), paired with a multi-part blog series and linked from the Ferrous README/Wiki.
- **Next-Gen C# / .NET Native Light-Up & Structured Concurrency:**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
  - Structured concurrency `TaskScope` nurseries guaranteeing spawned child tasks complete or cancel before leaving a `using` block (`std::thread::scope` / `tokio::task::JoinSet`).
