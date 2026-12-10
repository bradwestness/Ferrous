# Maintainer's Guide to Hardening an OSS .NET Repo

This guide walks open-source .NET library maintainers through hardening an existing codebase with Ferrous—**without breaking public APIs, taking a runtime NuGet dependency, or drowning in style lints on day one**.

Every rule and triage tier below comes from running Ferrous against 18+ production .NET repositories (see [[OSS Analyzer Sweep|OSS-Analyzer-Sweep]] for the empirical corpus and upstream fixes).

---

## Step 1: Run a Zero-Touch Baseline Scan

Don't modify `.csproj` files yet. Run `dotnet fe check` with `--warn-only --sarif` so multi-project/multi-TFM builds finish cleanly even if your repo sets `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` (see [[CLI Tool|CLI-Tool]] for all flags):

```bash
dotnet tool install -g Ferrous.Tool
dotnet fe check src/MyLibrary/MyLibrary.csproj --warn-only --sarif ferrous-baseline.sarif -c Release
```

`--sarif` merges every project and target framework into a single deduplicated SARIF 2.1.0 report, ready to inspect in VS Code/Rider or summarize by rule ID.

---

## Step 2: Triage by Tier (Bug-Finders First)

Existing codebases often report hundreds of stylistic warnings (`FE0406` null-forgiving `!`, `FE0415` narrowing casts, `FE0417` `// SAFETY:` comments). **Ignore those on your first pass.** Triage in three tiers so every minute goes straight to real production bugs:

### Tier 1 — High-Signal Bug Finders (Inspect Every Hit)

These rules have consistently caught real upstream crashes, deadlocks, memory leaks, and cancellation bugs across major .NET SDKs:

| Rule(s) | What It Catches | Typical Real-World Failure |
|---|---|---|
| **`FE0436`** | Unconditional self-recursion | Copy-paste typo in `Equals(object)` or property getter → guaranteed `StackOverflowException`. |
| **`FE0502`** | Lock / `SemaphoreSlim` held across `await` or leaked on early `continue` | Permanent semaphore leak and deadlock on error/retry paths. |
| **`FE0504`** | `using` resource disposed before returned `Task` completes | Premature disposal of `HttpClient`/`CancellationTokenSource`/stream inside non-`async` `Task`-returning wrappers. |
| **`FE0505`** | Whole-compilation static lock-order cycle | Two methods acquiring locks in opposite order (`A → B` vs `B → A`). |
| **`FE0507`** | Unguarded `.Result` / `.GetAwaiter().GetResult()` or double-await on `ValueTask` | Undefined behavior or pool corruption when a `ValueTask` completes asynchronously. |
| **`FE0419` / `FE0434` / `FE0442`** | Undisposed locals, fields (`Timer`, `SemaphoreSlim`), `HttpResponseMessage` retry overwrites, unfreed `GCHandle` / `NativeMemory` | Memory leaks, pinned GC arrays, runaway background timers keeping disposed clients rooted. |
| **`FE0506` / `FE0508`** | Dropped `CancellationToken` in `async` calls or infinite `async` loops | `Task.Delay(backoff)` or `semaphore.WaitAsync()` hanging past caller cancellation. |
| **`FE0443`** | Structured log template placeholder count mismatch | Passing an ID/parameter to `ILogger.Log*` with 0 `{Placeholder}` slots silently drops it from logs. |
| **`FE0408`** | Unobserved fire-and-forget `Task` / `ValueTask` | Silently dropped exceptions or unawaited cleanup tasks. |

### Tier 2 — Correctness, Determinism & AOT Hygiene

Once Tier 1 is clean, audit:
- **`FE0433`** (`GetHashCode()` reading mutable properties)
- **`FE0444`** (culture-dependent `int.Parse`/`ToString` without `CultureInfo.InvariantCulture`)
- **`FE0439`** (`ArrayPool<T>` rent/return & slice lifetime bugs)
- **`FE0445`** (reflection-based `JsonSerializer` breaking NativeAOT / trimming)
- **`FE0202` / `FE0204`** (overlapping mutable borrows & mutating a collection while iterating)

### Tier 3 — Opt-In Pedantic Hardening

Enable gradually once you want Rust-strict style discipline (see [[Pedantic Analyzers|Pedantic-Analyzers]] and [[Concurrency & Analyzers|Concurrency-Analyzers]] for full rule docs): `FE0406` (`!`), `FE0411` (empty `catch`), `FE0415` (narrowing casts), `FE0417` (`unsafe` / `// SAFETY:` comments), `FE0501` (mutable `static` fields).

---

## Step 3: Verify Every Finding Before Fixing

Before changing code for a diagnostic:

1. **Distinguish real bugs from intentional idioms.** For example, dual-mode sync/async libraries like Npgsql intentionally call `Read(async: false, ...).GetAwaiter().GetResult()` (`FE0507`) because the `async: false` flag guarantees synchronous completion, and a `SemaphoreSlim` whose `AvailableWaitHandle` is never accessed intentionally skips `Dispose()` to avoid `ObjectDisposedException` on concurrent `Release()`.
2. **Write a failing unit test first (fail-without-fix / pass-with-fix).** For every real bug, add a minimal deterministic test to your own test suite, verify it fails on unmodified code, apply the minimal fix, and verify the full fixture passes.
3. **Report genuine false positives upstream** rather than littering your repo with `#pragma warning disable FE...`—Ferrous's precision rules are continually hardened from real-world patterns.

---

## Step 4: Lock In Zero-Dependency Guardrails in CI

Once your Tier 1 hits are fixed, prevent regressions permanently with **zero runtime footprint** in your published NuGet packages:

1. Add `Ferrous.Analyzers` as a development-only analyzer (see [[Getting Started|Getting-Started]] for `dotnet fe init --analyzers-only` and `PrivateAssets="all"` details). Consumers of your library never pull in any Ferrous DLL.
2. Start by promoting **only the clean Tier 1 rules** to `error` in `.editorconfig` and setting un-triaged rules to `none` or `suggestion`, then ratchet up rule-by-rule over subsequent PRs:

```ini
[*.cs]
# Tier 1 bug-finders enforced as build errors
dotnet_diagnostic.FE0408.severity = error
dotnet_diagnostic.FE0419.severity = error
dotnet_diagnostic.FE0434.severity = error
dotnet_diagnostic.FE0436.severity = error
dotnet_diagnostic.FE0442.severity = error
dotnet_diagnostic.FE0443.severity = error
dotnet_diagnostic.FE0502.severity = error
dotnet_diagnostic.FE0504.severity = error
dotnet_diagnostic.FE0505.severity = error
dotnet_diagnostic.FE0506.severity = error
dotnet_diagnostic.FE0507.severity = error
dotnet_diagnostic.FE0508.severity = error
```

3. **Keep suppressions honest in CI** with `dotnet fe audit` (see [[CLI Tool|CLI-Tool]]):

```bash
dotnet fe audit . --suppressions --aot --cve --format sarif
```

`--suppressions` flags unjustified `#pragma warning disable FE*` pragmas so contributors (and coding agents) can't silently bypass hardened rules without an explicit justification.

---

## Step 5: Go Deeper (Optional)

- **Zero-dependency contract attributes (`<FerrousEmbedAttributes>true</FerrousEmbedAttributes>`):** Embed `internal` copies of `[MustUse]`, `[NoAlloc]`, `[ThreadConfined]`, or `[Consuming]` directly into your assembly—zero `Ferrous.Core` dependency—to enforce guard-struct disposal (`FE0205`) or zero-allocation hot paths (`FE0413`/`FE0422`).
- **Pair static analysis with dynamic deterministic simulation testing:** Static analyzers catch structural leaks, deadlocks, and dropped tokens at compile time; runtime interleaving races, lost wakeups, and timeout-boundary overflows need dynamic schedule exploration. See Faultline's [Maintainer DST Guide](https://github.com/bradwestness/Faultline/wiki/Maintainer-DST-Guide) for the complementary out-of-tree DST workflow.
