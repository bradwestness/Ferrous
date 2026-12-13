[![Ferrous Logo](https://raw.githubusercontent.com/bradwestness/Ferrous/main/assets/icon.png)](https://ferrous.westness.cc/)

# Ferrous

[![CI](https://github.com/bradwestness/Ferrous/actions/workflows/ci.yml/badge.svg)](https://github.com/bradwestness/Ferrous/actions/workflows/ci.yml)
[![Website & API Docs](https://github.com/bradwestness/Ferrous/actions/workflows/publish-docs.yml/badge.svg)](https://ferrous.westness.cc/)
[![NuGet](https://img.shields.io/nuget/v/Ferrous.svg)](https://www.nuget.org/packages/Ferrous/)
[![.NET 10 / 11](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/bradwestness/Ferrous/blob/main/LICENSE)

**Rust-grade compile-time safety, zero-allocation primitives, and Clippy-style diagnostics for .NET — built for strict builds and AI coding agents.**

`Ferrous` brings Rust's engineering guarantees to C#—data-owning `Mutex<T>` / `AsyncMutex<T>`, zero-allocation `ScopeGuard` / `Result<T, TError>` / `Option<T>`, zero-boxing `[DiscriminatedUnion]`, `[Newtype]`, `[TypedBuilder]`, and `[TryFromEnum]` source generators, cross-method CFG-based ownership / borrowing / typestate / resource-leak verification, and **`rustc`-style Roslyn diagnostics (`FE*`)** with the `dotnet fe` CLI.

## Progressive Adoption (Start in 10 Seconds)

You don't need to rewrite your app—or even edit a `.csproj`—to start using Ferrous. Adopt it one step at a time:

1. **Scan any repo with zero changes (`dotnet fe check`):**
   ```bash
   dotnet tool install -g Ferrous.Tool
   dotnet fe check --pedantic --summary
   # Legacy repo? Capture a baseline and fail CI only on *new* diagnostics:
   dotnet fe check --warn-only --sarif ferrous-baseline.sarif
   dotnet fe check --pedantic --baseline ferrous-baseline.sarif --format json
   ```
   Injects all Ferrous Roslyn analyzers into `dotnet build` to surface concurrency, memory, resource-leak, and AOT hazards immediately—with grouped `--summary` counts, `--baseline` diffing, `--rules` filtering, merged `--sarif`, `--format json`, and a zero-config GitHub Action (`uses: bradwestness/Ferrous@main`) that uploads SARIF directly to GitHub Code Scanning and posts a Markdown PR triage summary.

2. **Add real-time IDE squiggles & quick-fixes with zero runtime deps (`Ferrous.Analyzers`):**
   ```bash
   dotnet add package Ferrous.Analyzers
   # Or configure repo-wide in Directory.Build.props:
   dotnet fe init --analyzers-only --strict
   ```
   Marked `DevelopmentDependency=true` (`PrivateAssets="all"`), so it **never** leaks into a library's `.nuspec` or build output. Need `[MustUse]`, `[NoAlloc]`, `[Closed]`, `[ThreadConfined]`, or `[Consuming]` internally too? Enable `<FerrousEmbedAttributes>true</FerrousEmbedAttributes>` to emit `internal` copies—still zero shipped Ferrous DLLs.

3. **Adopt the full suite when you want the runtime types & generators (`Ferrous`):**
   ```bash
   dotnet add package Ferrous
   # Or scaffold a fresh project:
   dotnet new install Ferrous.Templates && dotnet new ferrous -n MyApp
   ```
   Pulls in zero-allocation `Result<T, E>`, `Option<T>`, `Mutex<T>`, `TaskScope`, `ScopeGuard`, `[DiscriminatedUnion]`, `[Newtype]`, `[TypedBuilder]`, and all analyzers.

### Why Ferrous for Agentic Coding?

AI coding agents write C# fast—and subtle .NET footguns slip past a default `dotnet build` (swallowed exceptions, `ValueTask` double-awaits, leaked `IDisposable`/`ArrayPool`/`NativeMemory` handles, `DbContext`/`List<T>` captured in `Task.Run`, cross-method lock-order deadlocks, reflection-based JSON in NativeAOT, format-string mismatches, dropped `CancellationToken`s). With `<FerrousPedantic>true</FerrousPedantic>` and `TreatWarningsAsErrors=true`, **the compiler becomes a deterministic, zero-hallucination guardrail**:

- **Catch subtle bugs on `dotnet build`:** Roslyn rules reject memory, concurrency, lifetime, format/time/AOT, and panic hazards before tests even run.
- **One-turn self-correction:** Every `FE*` diagnostic follows `rustc`'s `problem (note: ...) ; help: ...` format with secondary causal locations, telling humans and agents *exactly* how to fix the root cause.
- **Anti-suppression CI gates:** `dotnet fe audit . --suppressions --format json|sarif` flags unjustified `#pragma warning disable FE*` and `[SuppressMessage]` shortcuts so automated loops can't silence rules just to turn the build green.

> **Polyfill on `.NET 10`, light up natively on `.NET 11+` / C# 15+:** `[DiscriminatedUnion]` emits native `[Union]` + `TryGetValue`, `FE0400` recognizes C# 15's `closed` (`IsClosedTypeAttribute`) hierarchies, and all `net11.0` targets compile with `runtime-async=on` automatically.
>
> **New to Rust?** You don't need to know Rust to use Ferrous—see **[Rust Concepts for C# / .NET Developers](https://github.com/bradwestness/Ferrous/wiki/Concepts-Glossary)** for plain-English definitions of Newtypes, Typestates, Discriminated Unions, Ownership, Borrowing, RAII, and `Send`.
>
> **Hands-On Case Study:** Walk through a real-world, chapter-by-chapter port of the .NET Music Store (ASP.NET Core + EF Core SQLite + OpenAPI + Typestates) at **[ferrous.westness.cc/music-store/](https://ferrous.westness.cc/music-store/)** ([Companion Repo](https://github.com/bradwestness/FerrousMusicStore) · [Live Music Store API Docs](https://ferrous.westness.cc/music-store/api/)).
>
> **Deterministic Simulation Testing:** Ferrous's concurrency, off-heap slab/cache, `Instant`, and `Ferrous.Http` primitives are battle-tested across `.NET 10` & `.NET 11` (`runtime-async=on`) using sister project **[Faultline](https://faultline.westness.cc/)**—read **[Simulation Testing with Faultline](https://github.com/bradwestness/Ferrous/wiki/Simulation-Testing-with-Faultline)** for the real bugs and `.NET 11` runtime-async subtleties it uncovered.
>
> **Proven on Production .NET OSS:** Zero-touch `dotnet fe check` sweeps across 15+ major open-source .NET repositories (including Kestrel, EF Core, Orleans, YARP, Npgsql, and more) run with 0 analyzer crashes—see the **[OSS Analyzer Sweep](https://github.com/bradwestness/Ferrous/wiki/OSS-Analyzer-Sweep)**.

## Packages

Install the full suite (`dotnet add package Ferrous`), install **analyzers only** with zero runtime dependencies (`dotnet add package Ferrous.Analyzers`), or pick individual packages a la carte:

| Package | Category | Description |
| :--- | :---: | :--- |
| **`Ferrous`** | Metapackage | Pulls in all runtime libraries, source generators, and Roslyn analyzers |
| **`Ferrous.Analyzers`** | Analyzers Only | Zero-runtime-dependency (`DevelopmentDependency=true`) bundle of all Ferrous Roslyn analyzers, code fixes, `<FerrousPedantic>true</FerrousPedantic>`, and optional internal `<FerrousEmbedAttributes>true</FerrousEmbedAttributes>` |
| **`Ferrous.Core`** | Contracts | Shared attributes (`[MustUse]`, `[DiscriminatedUnion]`, `[Newtype]`, `[TypedBuilder]`, `[TryFromEnum]`, `[InlineVec]`, `[Consuming]`, `[ConsumesSelf]`, `[Borrow]`, `[BorrowMut]`, `[Typestate]`, `[ThreadConfined]`, `[NoDefault]`, `[NoAlloc]`, `[Checked]`, `[Closed]`, `[Immutable]`) and `FerrousDiagnostics` constants |
| **`Ferrous.Guard`** | Runtime | Zero-allocation `ref struct` RAII guards, buffers & off-heap allocators (`ScopeGuard`, `ScopedValue<T>`, `RentedBuffer<T>`, `SmallBuffer<T>`, `FixedList<T>`, `FixedRingBuffer<T>`, `NativeArena`, `NativeSlabPool` with zero-pinning `Memory<byte>`/`IMemoryOwner<byte>`, `NativeSlabCache<TKey>`, `SlotMap<T>`, `FixedLruCache<K, V>`, `Mem`) |
| **`Ferrous.Results`** | Runtime | Allocation-free `Result<T, TError>`, `Option<T>`, `CheckedMath`, `NonZero<T>`, `NonEmptyString`, `NonEmptyList<T>`, `NonEmptyReadOnlySpan<T>`, `CowStr`/`CowMemory<T>`, `OnceCell<T>`, `Instant`, safe `.Get(...)`, and span `TrySplitOnce`/`Windows`/`Chunks` |
| **`Ferrous.Concurrency`** | Runtime | Data-owning `Mutex<T>`, `AsyncMutex<T>`, `RwLock<T>`, `AsyncRwLock<T>`, `OnceLock<T>`, `LazyLock<T>`, `TypedChannel`, `WatchChannel`, wait-free `SpscRingBuffer<T>`, sharded `ConcurrentClockCache<K, V>`, `PooledValueTaskSource<T>`, and structured concurrency `TaskScope` (`.NET 11` `runtime-async=on`) |
| **`Ferrous.Unions`** | Generator | `IIncrementalGenerator` for zero-boxing `[DiscriminatedUnion]` (`.NET 11` `[Union]` light-up, `[ErrorMessage]`, JSON converters), validated `[Newtype]` structs, `[TypedBuilder]` typestate builders (`FE0102`), `[TryFromEnum]` (`FE0103`), and `[InlineVec]` `[InlineArray]` vectors (`FE0104`) |
| **`Ferrous.Annotations`** | Analyzer | Roslyn analyzer (`FE0001`) enforcing `[MustUse]` on methods, constructors, types, and awaited tasks |
| **`Ferrous.Ownership`** | Analyzer | CFG-based Roslyn analyzers (`FE0200`–`FE0205`) enforcing move semantics, cross-method borrowing exclusivity/escape, live-span/enumerator collection mutation checks, and `[MustUse]` disposable guard copy prevention |
| **`Ferrous.States`** | Analyzer | Typestate protocol verifier (`FE0300`–`FE0303`) for linear state machines (`[Typestate]`) |
| **`Ferrous.CodeFixes`** | Code Fixes | Roslyn IDE quick-fixes for 25 rules (`FE0001`–`FE0503`) + 5 on-demand `Ctrl+.` migration refactorings (`throw` → `Result`, `T?` → `Option`, primitive → `[Newtype]`, `record` → `[DiscriminatedUnion]`, `lock` → `Mutex<T>`) |
| **`Ferrous.Pedantic`** | Analyzer | Clippy-style pedantic lints (`FE0400`–`FE0446`, including `IMemoryOwner`/`ArrayPool`/`NativeMemory`/`GCHandle`/`[InlineArray]`/`stackalloc` memory safety, format-string arity, culture invariance, `TimeProvider` discipline, NativeAOT JSON, & cross-method handoff) + `<FerrousPedantic>true</FerrousPedantic>` |
| **`Ferrous.Concurrency.Analyzers`** | Analyzer | Thread-safety analyzers (`FE0500` `!Send`/mutable-capture races, `FE0501` mutable static state, `FE0502` lock-across-`await`, `FE0503` detached `Task.Run`, `FE0504` disposed-before-await, `FE0505` lock-order deadlock cycles, `FE0506` `CancellationToken` propagation, `FE0507` `ValueTask` UB, `FE0508` uncancellable async loops) |
| **`Ferrous.AspNetCore`** | Web (Opt-In) | Minimal API `Result`/`Option` → `IResult` / RFC 7807 `ProblemDetails`, `.WithFerrousResults()`, and `.AddFerrousOpenApi()` (zero reflection, NativeAOT-ready) |
| **`Ferrous.EntityFrameworkCore`** | Data (Opt-In) | EF Core `ValueConverter`s for `NonEmptyString`, `NonZero<T>`, and `[Newtype]` (`UseFerrousConventions()` / `UseFerrousNewtypes()`) + `FirstOrErrAsync` / `SingleOrErrAsync` |
| **`Ferrous.Http`** | HTTP (Opt-In) | Exception-free `HttpClient` extensions returning `Task<Result<T, HttpError>>` (`[DiscriminatedUnion]`) with NativeAOT `JsonTypeInfo<T>` overloads |
| **`Ferrous.Testing`** | Testing | `trybuild`-style `CompileAssert`, `proptest`-style `PropAssert.ForAll` / `ForAllAsync` + `Gen<T>` shrinking, `Result`/`Option` assertions, and `AllocAssert` (`Zero`/`ZeroAsync`/`PerOperation`/`NoGc`) |
| **`Ferrous.Tool`** | CLI Tool | `dotnet fe` global/local tool (`check`, `expand`, `graph`, `init`, `audit`, `doctest`, `test`, `doc`, `migrate`, `bench`) |
| **`Ferrous.Templates`** | Template | `dotnet new ferrous` project template pre-wired with `<FerrousPedantic>true</FerrousPedantic>`, CPM, lockfiles, and NativeAOT |

## Quick Examples

### Scope Guards (`Ferrous.Guard`)

```csharp
using Ferrous.Guard;

// Allocation-free with explicit state (no closure allocation)
using var guard = ScopeGuard.Defer(resource, static r => r.Release());

// Commit / rollback pattern
using var rollback = ScopeGuard.Defer(tx, static t => t.Rollback());
tx.Commit();
rollback.Dismiss();
```

### Results & Options (`Ferrous.Results`)

```csharp
using Ferrous.Results;

Result<int, string> ParsePort(string input) =>
    int.TryParse(input, out int port) && port is > 0 and <= 65535
        ? Result.Ok<int, string>(port)
        : Result.Err<int, string>($"Invalid port: {input}");

string message = ParsePort("8080")
    .Map(p => p + 1)
    .Match(
        onOk: p => $"Listening on {p}",
        onErr: err => $"Error: {err}");
```

### Discriminated Unions (`Ferrous.Unions`)

```csharp
using Ferrous;

[DiscriminatedUnion]
public readonly partial struct Shape
{
    public static partial Shape Circle(double radius);
    public static partial Shape Rect(double width, double height);
    public static partial Shape Point();
}

// Works on .NET 10 and .NET 11 with zero boxing
double area = Shape.Circle(3.0).Match(
    onCircle: r => Math.PI * r * r,
    onRect: (w, h) => w * h,
    onPoint: () => 0.0);

// On .NET 11 / C# 15, native exhaustive `switch` lights up automatically
double areaNet11 = Shape.Circle(3.0) switch
{
    Shape.CircleCase c => Math.PI * c.radius * c.radius,
    Shape.RectCase r => r.width * r.height,
    Shape.PointCase => 0.0,
};
```

### `[MustUse]` Analyzer (`Ferrous.Annotations`)

```csharp
using Ferrous;

[MustUse("Check the error code.")]
int Save() => 0;

Save();
// warning FE0001: unused value of 'Save()' that must be used (note: Check the error code.);
//   help: assign it to a variable or explicitly discard it with '_ = ...'

_ = Save(); // OK (explicit discard)
```

### Ownership & Typestate Protocols (`Ferrous.Ownership` + `Ferrous.States`)

```csharp
using Ferrous;

[Typestate(IsInitial = true)]
public sealed class Draft
{
    public string Body { get; set; } = "";

    [ConsumesSelf]
    public Published Publish() => new Published();
}

[Typestate]
public sealed class Published { }

var draft = new Draft();
var published = draft.Publish(); // OK: consumes `draft`
_ = draft.Body;
// error FE0200: use of moved value 'draft': value moved into 'Publish()' at line 16;
//   help: reassign 'draft' before reusing it, or avoid consuming it

_ = new Published();
// error FE0300: cannot construct non-initial typestate 'Published' directly;
//   help: transition from an initial state via a [ConsumesSelf] method,
//   or mark 'Published' with [Typestate(IsInitial = true)] if it is an entry state
```

Every `FE*` diagnostic follows a `rustc`-inspired format—concise problem summary, causal move-site location (wired into IDE `AdditionalLocations` so you can jump straight to where a value was moved), an actionable `help:` hint, and a clickable `helpLinkUri` pointing directly to the Wiki guide.

### Rust-Grade Testing (`Ferrous.Testing`)

```csharp
using Ferrous.Results;
using Ferrous.Testing;

// Framework-agnostic assertions (xUnit, NUnit, MSTest, TUnit)
int port = ParsePort("8080").AssertOk();

// Zero-allocation unit-test companion to [NoAlloc]
AllocAssert.Zero(static () => Result.Ok<int, string>(41).Map(static x => x + 1));

// trybuild-style compile-fail verification for [Typestate], [Consuming], [BorrowMut], etc.
CompileAssert.Fails("""
    using Ferrous;
    public static class Demo
    {
        public static void Take([Consuming] string s) { }
        public static void Run() { var b = "hi"; Take(b); _ = b.Length; }
    }
    """, "FE0200");
```

### CLI Tooling, Doc-Tests & Static API Docs (`dotnet fe` + `dotnet new ferrous`)

```bash
# Scaffold a new Rust-strict .NET app (CPM, lockfile, NativeAOT, <FerrousPedantic>true</FerrousPedantic>)
dotnet new install Ferrous.Templates
dotnet new ferrous -n MyApp

# Install the CLI tool
dotnet tool install -g Ferrous.Tool

# Build a zero-config, searchable static HTML API docs site with Roslyn syntax highlighting,
# full XML docs (exceptions, params, returns, examples), theme toggle, and Mermaid [Typestate] graphs
dotnet fe doc ./src --output ./docs-site --title "My API Reference" --logo ./assets/icon.png

# Run executable XML <example><code> & Markdown doc-tests (or both unit + doc tests together)
dotnet fe doctest ./src
dotnet fe test .

# Inspect generated [DiscriminatedUnion]/[Newtype] code, visualize [Typestate] graphs, and audit hygiene
dotnet fe expand ./src --type Shape
dotnet fe graph ./src --format mermaid --write README.md
dotnet fe audit . --packages --allow-licenses MIT --lockfile --semver --aot --cve --suppressions
```

Live example: Ferrous dogfoods `dotnet fe doc` to publish its own [API Reference](https://ferrous.westness.cc/api/) on [ferrous.westness.cc](https://ferrous.westness.cc/).

## Target Frameworks

- Runtime packages target `net10.0` and `net11.0` (NativeAOT-compatible and trimmable).
- Roslyn generators and analyzers target `netstandard2.0` per Roslyn host requirements.

## Building & Testing

```bash
dotnet format --verify-no-changes
dotnet build -c Release
dotnet test -c Release
```

See [ferrous.westness.cc](https://ferrous.westness.cc/), the [Ferrous Music Store Case Study](https://ferrous.westness.cc/music-store/), [ROADMAP.md](https://github.com/bradwestness/Ferrous/blob/main/ROADMAP.md) for what's next, [CHANGELOG.md](https://github.com/bradwestness/Ferrous/blob/main/CHANGELOG.md) for release notes, the [API Reference](https://ferrous.westness.cc/api/) (built with `dotnet fe doc`), and the [Wiki](https://github.com/bradwestness/Ferrous/wiki) for detailed guides.
