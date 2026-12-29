# AGENTS.md

Guidance for AI coding agents working in the **Ferrous** repository.

## North Star & Polyfill / Native Light-Up Philosophy

The overall goal of **Ferrous** is to bring **full Rust-like compile-time safety, zero-allocation primitives, and ergonomic diagnostics to .NET**—while staying ahead of the C# / .NET language roadmap:

- **Polyfill on current LTS (`.NET 10`), light up natively on newer SDKs (`.NET 11+` / C# 15+):** Whenever a Rust-inspired capability is landing or planned in C# / .NET, Ferrous provides an attribute/generator/analyzer polyfill on `.NET 10` and automatically detects & integrates with the native compiler/runtime metadata when targeting `.NET 11+`:
  - **Unions:** `[DiscriminatedUnion]` polyfills zero-boxing unions on `.NET 10` and automatically emits `[System.Runtime.CompilerServices.Union]` + `TryGetValue` protocol on `.NET 11` / C# 15.
  - **Closed Hierarchies:** `[Closed]` polyfills closed-hierarchy exhaustiveness (`FE0400`) on `.NET 10`, and `FE0400` automatically recognizes C# 15's native `closed` keyword (`System.Runtime.CompilerServices.IsClosedTypeAttribute`) on `.NET 11+`.
  - **Runtime Async:** All `net11.0` targets automatically compile with `<Features>runtime-async=on</Features>` via root `Directory.Build.targets`.
- **Design for upcoming C# 16 / `.NET 12+` (`csharplang`) directions:** Keep APIs and diagnostics aligned so future native features light up cleanly without breaking users:
  - **Non-defaultable value types (`csharplang#146`)** ↔ `[NoDefault]` (`FE0404`).
  - **Roles & Extension Members (`csharplang#5485` / `#5496`, C# 14/15 `extension` blocks)** ↔ `[Newtype]` and safe collection extensions.
  - **Memory / `unsafe` safety & inline struct union refinements** ↔ `FE0412` (defensive copies), `[NoAlloc]` (`FE0413`), `FE0417` (`// SAFETY:` comments), and zero-boxing `[DiscriminatedUnion]`.

## Project Overview

`Ferrous` is a family of zero-allocation .NET runtime primitives, Roslyn source generators, and static analyzers inspired by Rust:

- `src/Ferrous` — Top-level NuGet metapackage (`IncludeBuildOutput=false`) pulling in all `Ferrous.*` packages with `PrivateAssets="none"` so analyzers/generators flow transitively.
- `src/Ferrous.Analyzers` — Zero-runtime-dependency (`DevelopmentDependency=true`) Roslyn analyzer & code-fix bundle (`Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States`, `Ferrous.Pedantic`, `Ferrous.Concurrency.Analyzers`, `Ferrous.CodeFixes`) plus opt-in `EmbeddedAttributesGenerator` (`<FerrousEmbedAttributes>true</FerrousEmbedAttributes>`).
- `src/Ferrous.Core` — Shared attribute contracts (`[MustUse]`, `[DiscriminatedUnion]`, `[Newtype]`, `[Consuming]`, `[ConsumesSelf]`, `[Borrow]`, `[BorrowMut]`, `[Typestate]`, `[ThreadConfined]`, `[NoDefault]`, `[NoAlloc]`, `[Checked]`, `[Closed]`, `[Immutable]`), multi-targeted `netstandard2.0;net10.0;net11.0`.
- `src/Ferrous.Guard` — Stack-allocated `ref struct` scope guards (`ScopeGuard`, `ScopeGuard<TState>`).
- `src/Ferrous.Results` — Allocation-free `readonly struct` `Result<T, TError>`, `Option<T>`, and `CheckedMath`.
- `src/Ferrous.Concurrency` — Data-owning `Mutex<T>` (`ref struct MutexGuard<T>`) and `AsyncMutex<T>` (`.NET 11` `runtime-async=on`).
- `src/Ferrous.Concurrency.Analyzers` — Thread-safety analyzers (`FE0500` `!Send`/`[ThreadConfined]`, `FE0501` mutable static state, `FE0502` lock-across-`await`, `netstandard2.0`).
- `src/Ferrous.Annotations` — Roslyn analyzer (`FE0001`) enforcing `[MustUse]` (`netstandard2.0`).
- `src/Ferrous.Unions` — Incremental source generators for zero-boxing `[DiscriminatedUnion]` (`FE0100`, with `.NET 11` `[Union]` light-up + JSON converters) and `[Newtype]` (`FE0101`, `netstandard2.0`).
- `src/Ferrous.Ownership` — CFG-based Roslyn analyzers (`FE0200`–`FE0203`) enforcing move semantics and borrowing exclusivity/escape (`netstandard2.0`).
- `src/Ferrous.States` — Roslyn analyzer (`FE0300`–`FE0303`) enforcing linear `[Typestate]` (`IsInitial`/`IsTerminal`) protocols (`netstandard2.0`).
- `src/Ferrous.Pedantic` — Clippy-style pedantic analyzers (`FE0400`–`FE0419`) + `<FerrousPedantic>true</FerrousPedantic>` strict preset (`netstandard2.0`).
- `src/Ferrous.CodeFixes` — Roslyn IDE quick-fixes (`FE0001`, `FE0301`, `FE0400`, `FE0401`, `FE0403`, `netstandard2.0`).
- `src/Ferrous.Tool` — `dotnet fe` CLI tool (`check`, `expand`, `graph`, `init`, `audit`, `doctest`, `test`, `doc`, `migrate`, `bench`).

## Repository Invariants

1. **Multi-targeting:** Runtime libraries target `net10.0;net11.0` (`Ferrous.Core` also targets `netstandard2.0`). Roslyn analyzers/generators target `netstandard2.0`. All `net11.0` targets compile with .NET 11 runtime async enabled (`<Features>runtime-async=on</Features>` via root `Directory.Build.targets`).
2. **Strict build settings:** `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `GenerateDocumentationFile=true`, NativeAOT/trimming analyzers (`IsAotCompatible`, `IsTrimmable` on non-`netstandard2.0` TFMs), and Central Package Management (`Directory.Packages.props`).
3. **Formatting & Modularity:**
   - Enforced in CI via `dotnet format --verify-no-changes --no-restore` and `.editorconfig` (`IDE0055`, `IDE2000`–`IDE2006`).
   - Roslyn maintainability rules (`CA1502` cyclomatic complexity, `CA1505` maintainability index, `CA1506` class coupling) are enabled on `src/**/*.cs` via `src/CodeMetricsConfig.txt` and treated as errors.
   - Keep classes cohesive and single-responsibility (`./scripts/check-file-sizes.sh` enforces a strict 500-line ceiling on every `src/**/*.cs` file with zero baseline exceptions). Never use `partial` classes purely to split a god class across files—instead decompose into focused collaborating classes (e.g., dedicated `*Command`, `*Emitter`, or `*Checker` types).
4. **Coverage floor:** CI enforces >= 90.0% line coverage per package.
5. **Dogfooding policy:**
   - Production libraries (`Ferrous.Guard`, `Ferrous.Results`) and `Ferrous.Tool` dogfood `Ferrous.Annotations`, `Ferrous.Ownership`, `Ferrous.States`, and `Ferrous.Pedantic` as compile-time analyzers (`OutputItemType="Analyzer" ReferenceOutputAssembly="false" PrivateAssets="all"`).
   - All `src/` projects also enable `Faultline.Analyzers` (`PrivateAssets="all"`) for determinism hygiene without adding any runtime or NuGet dependency for downstream consumers.
   - All `tests/` projects dogfood `Ferrous.Annotations`, `Ferrous.Ownership`, and `Ferrous.States`.
   - CI dogfoods `Ferrous.Tool` by running `dotnet fe audit .` against the repository itself.
   - Keep `netstandard2.0` Roslyn analyzer/generator DLLs self-contained (no runtime dependencies on `Ferrous.Guard` or `Ferrous.Results`), and keep a la carte runtime packages decoupled from one another.
6. **Deterministic Simulation Testing (`tests/Ferrous.Simulation.Tests`):**
   - Keep the default seed counts in `tests/Ferrous.Simulation.Tests` fast (~150 ms total) via `SimConfig.Seeds(...)` so the suite runs automatically in CI on every PR across both `net10.0` and `net11.0` (`runtime-async=on`).
   - Whenever adding or modifying concurrency, threading, async, off-heap/native slab, clock/time, or HTTP/networking primitives (`Ferrous.Concurrency`, `Ferrous.Guard`, `Instant`, `Ferrous.Http`, etc.), add or update Faultline simulation tests in `tests/Ferrous.Simulation.Tests` covering `SimRunner.Explore`, bounded-preemption `SimRunner.ExploreSchedules`, `SweepCancellation`/`SweepException` (where async), and `AssertDeterministic`.
7. **Diagnostic Design Standards (Rust-Style Messages):**
   - Every `FE*` diagnostic message MUST follow the Rust-inspired structure: concise lowercase problem summary + optional `(note: ...)` context + actionable `; help: ...` fix hint (e.g., `use of moved value 'buf': value moved into 'Send()' at line 14; help: reassign 'buf' before reusing it, or avoid consuming it`).
   - Whenever a diagnostic has a secondary causal site (such as a move/consumption site in `Ferrous.Ownership`), attach it via `additionalLocations` in `Diagnostic.Create(...)` and reference the line/symbol in the message.
   - Every `DiagnosticDescriptor` MUST set `helpLinkUri` to the corresponding Ferrous Wiki guide (`https://github.com/bradwestness/Ferrous/wiki/<Page>`).
   - Keep `AnalyzerReleases.Shipped.md` / `AnalyzerReleases.Unshipped.md` up to date for all rules.

## Independent Adversarial Review & Deep Fuzz Hardening

Before committing or releasing any new primitive, concurrency/lock-free structure, off-heap/unsafe native allocator or slab type, `Memory<T>`/`IMemoryOwner<T>` interop, or non-trivial Roslyn analyzer/generator change:

1. **Run Convergent Adversarial Review (`review-loop`):**
   - Run the repository's `review-loop` skill (`.agents/skills/review-loop/SKILL.md` via `run_workflow` using `.agents/skills/review-loop/scripts/review_loop.py`) scoped to the newly added or modified files (typically 2–18 files, `min_severity="high"`, `max_rounds=4`), launching focused, independent read-only reviewer subagents (`research`) split by attack surface so the implementing agent does not grade its own work:
     - **Memory, Native & Lifetime Auditor:** UAF, double-free, native leaks, pointer/stride overflow, `AlignOf<T>()`/`LayoutKind.Auto` alignment, ABA on recycled slots/pins/`MemoryHandle`, `ArrayPool` self-aliasing/clearing, finalizers.
     - **Lock-Free, Seqlock & Memory-Ordering Auditor:** ARM64/x86_64 acquire/release fences, seqlock sequence wraparound, cache-line false sharing (64 B & 128 B), probe-table exhaustion/infinite loops, unreachable shards.
     - **Async, Cancellation & Re-entrancy Auditor:** `IValueTaskSource` state-machine wedging & double-await, throwing continuations, `CancellationTokenRegistration.Dispose()` AB-BA deadlocks (prefer `UnsafeRegister` + `Unregister()`), `lock` re-entrancy, task/CTS draining on cancel/exception.
     - **Edge-Cases, Invariants & Analyzer Auditor:** Generic static-field collisions, `Enumerator` mutation/`default`/overflow, custom throwing/non-reflexive/re-entrant comparers, `AllocAssert` measurement bias on `.NET 10` & `.NET 11` (`runtime-async=on`), and Roslyn false positives/negatives (`ReducedFrom`, `PartialImplementationPart`, `try/catch`, cold contexts, modern C# operations).
   - Require every reviewer to inspect every line of the target files and report only concrete, verified findings ranked `Critical` / `High` / `Medium` / `Low` with exact file/line citations, step-by-step repros, and minimal fixes.
2. **Harden & Add Deterministic Regression Tests:**
   - Fix every verified `Critical`, `High`, and `Medium` finding (and clear `Low`/doc accuracy issues) before shipping.
   - Add a deterministic unit regression test reproducing each `Critical`/`High` bug (plus `AllocAssert.Zero` / `AllocAssert.PerOperation` verification for zero-allocation claims).
3. **Run Deep Faultline Fuzzing Across `.NET 10` & `.NET 11`:**
   - Run a **50×** targeted fuzz pass on newly added/modified simulation tests and a **10×** pass on the full simulation suite before committing:
     ```bash
     FAULTLINE_SEED_MULTIPLIER=50 dotnet test tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj -c Release --filter <NewOrModifiedSimTests>
     FAULTLINE_SEED_MULTIPLIER=10 dotnet test tests/Ferrous.Simulation.Tests/Ferrous.Simulation.Tests.csproj -c Release
     ```
## Repository Hygiene & Bookkeeping Sweep

After every notable feature, API change, milestone, or bug fix, run a bookkeeping sweep so all user-facing and planning artifacts stay in sync in the same commit/PR:

1. **`CHANGELOG.md`** — Add a concise entry under `## [Unreleased]` following [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) (move entries under a dated `## [x.y.z] - YYYY-MM-DD` heading when cutting a release). This is the single historical record of completed work.
2. **`ROADMAP.md` (Analyze & Refresh)** — Keep `ROADMAP.md` strictly forward-looking in **Now / Next / Later** order (prioritized by value/impact):
   - **Remove** items once shipped (they belong in `CHANGELOG.md`, never as checked-off boxes in `ROADMAP.md`).
   - **Analyze** the library after implementing a set of changes for **new opportunities unlocked by what just landed** (e.g., new analyzer rules, CLI workflows, cross-package integrations, ergonomic gaps, or `.NET 11+` / C# 15+ light-ups).
   - **Refresh & re-prioritize** **Now / Next / Later** with those newly discovered opportunities and promote remaining items accordingly.
3. **`docs/` (GitHub Wiki)** — Update relevant pages in `docs/` (and `docs/_Sidebar.md` if pages are added/renamed/removed). `publish-wiki.yml` syncs `docs/` to the GitHub Wiki with `rsync --delete`.
4. **`README.md` & Package READMEs** — Keep the root `README.md` (adoption paths, examples, package table) and per-package `src/Ferrous.*/README.md` files accurate, using pure Markdown and absolute `https://github.com/bradwestness/Ferrous/...` URLs for NuGet.org compatibility.
5. **`site/` (`https://ferrous.westness.cc`)** — Update the Slipform + Tarmac templates under `site/views/` (and browser Wasm controller under `site/client/` when interactivity changes) whenever headline capabilities, install flows, or CLI workflows change.

## Branch & Pull Request Workflow

All changes MUST land on `main` via short-lived, semantically named Pull Requests—never commit or push directly to `main`:

1. **Always create a semantically named branch off up-to-date `main`:** Use conventional prefixes (`feat/<slug>`, `fix/<slug>`, `refactor/<slug>`, `perf/<slug>`, `chore/<slug>`, or `docs/<slug>`).
2. **Run `review-loop` (for non-trivial changes) and all local verification gates on the branch** before opening or updating the PR.
3. **Open a Pull Request against `main`** (`gh pr create`) with a concise summary and verification notes.
4. **Wait for required CI checks** (`build-and-unit-tests`) to pass, then **squash-merge** into `main` (`gh pr merge --squash`). GitHub automatically deletes the merged remote branch. Immediately switch back to `main`, run `git pull --ff-only && git fetch --prune`, and delete the merged local branch (`git branch -D <branch>`).

## Standard Verification Commands

```bash
./scripts/check-file-sizes.sh
dotnet restore
dotnet format --verify-no-changes --no-restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
dotnet pack -c Release -o ./artifacts
```

*(Note on Fedora Silverblue/Bazzite where `/home` symlinks to `/var/home`: run `cd "$(pwd -P)"` to the canonical path before `dotnet build` / `dotnet test` if MSBuild reports duplicate dgspec or missing `obj/.../ref/` paths.)*
