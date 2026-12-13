# CLI Tool (`dotnet fe`)

Install **`Ferrous.Tool`** as a global or local .NET tool:

```bash
dotnet tool install -g Ferrous.Tool
```

---

## Typical Workflow

1. **Bootstrap Rust-strict settings in a repo:**
   ```bash
   dotnet fe init --strict
   # Or configure zero-runtime-dependency Ferrous.Analyzers repo-wide:
   dotnet fe init --analyzers-only --strict
   ```
   Generates `.editorconfig` entries for all `FE0001`–`FE0508` rules (elevating warnings to `error` when `--strict` is passed) and creates/updates `Directory.Build.props` with `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>latest-recommended</AnalysisLevel>`, and `<FerrousPedantic>true</FerrousPedantic>` (also available without `--strict` via `--props`, or with `Ferrous.Analyzers` `PrivateAssets="all"` via `--analyzers-only`). Idempotent on re-runs.

2. **Run Ferrous Roslyn analyzers on any repo without editing `.csproj` files:**
   ```bash
   # Full strict check with merged SARIF 2.1.0 + grouped triage summary
   dotnet fe check --pedantic --summary --sarif ferrous.sarif

   # Incremental adoption on legacy repos: capture a baseline, then fail CI only on new diagnostics
   dotnet fe check --warn-only --sarif ferrous-baseline.sarif
   dotnet fe check --pedantic --baseline ferrous-baseline.sarif --summary

   # Filter to specific rule families/IDs and emit machine-readable JSON for CI/agents
   dotnet fe check --pedantic --rules FE05,FE0407 --format json
   ```
   Injects the bundled Ferrous Roslyn analyzers (`FE0001`, `FE0200`–`FE0205`, `FE0300`–`FE0303`, `FE0400`–`FE0446`, `FE0500`–`FE0508`) directly into `dotnet build` via MSBuild without modifying project files or adding package references. Pass `--embed-attributes` to also emit `internal` Ferrous attributes during the check.

   **Zero-Config GitHub Action & Code Scanning:**
   ```yaml
   permissions:
     contents: read
     security-events: write

   steps:
     - uses: actions/checkout@v7
     - uses: actions/setup-dotnet@v6
       with:
         dotnet-version: '10.0.x'
     - uses: bradwestness/Ferrous@main
       with:
         pedantic: 'true'
         # Optional incremental adoption on legacy repos:
         # baseline: ferrous-baseline.sarif
         # rules: FE05,FE0407
   ```
   Installs `Ferrous.Tool`, runs `dotnet fe check --format json --sarif ferrous.sarif`, writes a Markdown triage table to the GitHub Actions job summary, uploads SARIF 2.1.0 directly to GitHub Code Scanning (even when findings fail the build), and exposes `passed`, `total`, `errors`, `warnings`, `new-count`, `baselined-count`, `resolved-count`, and `sarif-file` step outputs. Set `upload-sarif: 'false'` on fork PRs or repos without Code Scanning to fall back automatically to native workflow annotations.

3. **Enforce build, supply-chain & NativeAOT hygiene in CI:**
   ```bash
   dotnet fe audit . --packages --allow-licenses MIT --lockfile --semver --aot --cve --suppressions --format json
   ```
   Verifies `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>`, pinned package versions, SPDX license allowlists, `packages.lock.json`, `<EnablePackageValidation>true</EnablePackageValidation>`, NativeAOT/trimming readiness, and `dotnet list package --vulnerable --deprecated`.

4. **Build a zero-config, searchable API docs site (like `cargo doc`):**
   ```bash
   dotnet fe doc ./src --output ./docs-site --title "My API Reference" --logo ./assets/icon.png --open
   ```
   Generates a static HTML site directly from Roslyn syntax trees and `///` XML doc comments—no DocFX config needed. Includes:
   - Roslyn-powered zero-JS C# syntax highlighting (`SyntaxFactory.ParseTokens`)
   - Full XML doc rendering (`<summary>`, `<remarks>`, `<typeparam>`, `<param>`, `<returns>`, `<exception>`, `<value>`, `<example><code>`), clickable cross-page `<see cref="..."/>` links, and `<inheritdoc />` resolution from base types/interfaces
   - Ferrous attribute badges, `[DiscriminatedUnion]` variant tables, `[Newtype]` wrapper cards, and embedded Mermaid `[Typestate]` graphs
   - Collapsible left-hand namespace/type outline sidebar, mobile slide-over drawer, client-side instant search (`/`), system-aware light/dark theme toggle, content-fingerprinted CSS/JS filenames, and `--watch` live-rebuild mode

   See Ferrous's own dogfooded site at [https://ferrous.westness.cc/api/](https://ferrous.westness.cc/api/).

5. **Run executable doc-tests & unit tests together (like `cargo test`):**
   ```bash
   dotnet fe doctest ./src
   dotnet fe test .
   ```
   Extracts, compiles, and runs `/// <example><code>` XML doc blocks and fenced ` ```csharp ` Markdown blocks (supporting `no_run`, `ignore`, `compile_fail`, and `compile_fail(FE0200)`).

6. **Generate & verify typestate diagrams:**
   ```bash
   dotnet fe graph src/ --format mermaid --write README.md
   ```
   Scans `[Typestate]` (`IsInitial`, `IsTerminal`) and `[ConsumesSelf]` declarations, emits a Mermaid `stateDiagram-v2`, optionally updates Markdown files in-place, and warns about unreachable or non-terminal dead-end states.

7. **Inspect generated union & newtype code (like `cargo expand`):**
   ```bash
   dotnet fe expand src/PaymentEvent.cs --type PaymentEvent
   ```
   Runs `Ferrous.Unions` directly on your C# files and prints the exact `.g.cs` output to stdout.

---

## Command Reference

| Command | Description |
| :--- | :--- |
| `dotnet fe expand <path> [--type <Name>]` | Expand `[DiscriminatedUnion]` and `[Newtype]` source-generator output (including generated `System.Text.Json` converters) to stdout. |
| `dotnet fe graph <path> [--format mermaid\|text] [--write <file>]` | Render `[Typestate]` state diagrams (including `IsInitial` and `IsTerminal`), optionally write them into Markdown docs between markers, and detect unreachable or dead-end states. |
| `dotnet fe init [dir] [--strict] [--props] [--analyzers-only]` | Write `FE0001`–`FE0508` `.editorconfig` rules (`--strict` elevates warnings to `error` and also configures `Directory.Build.props` with `TreatWarningsAsErrors=true`, `Nullable=enable`, `AnalysisLevel=latest-recommended`, and `FerrousPedantic=true`; `--props` configures `Directory.Build.props` without strict `.editorconfig` severities; `--analyzers-only` also adds a `PrivateAssets="all"` reference to `Ferrous.Analyzers`). |
| `dotnet fe check [path] [--pedantic] [--warn-only] [--summary] [--baseline <sarif>] [--rules <prefix\|id,...>] [--format text\|json] [--sarif <file>] [--embed-attributes] [-c <config>] [--no-restore] [--no-relax-tests]` | Inject bundled Ferrous Roslyn analyzers into `dotnet build` for any `.csproj` / `.sln` without modifying project files or taking a NuGet dependency. Supports grouped rule/project triage (`--summary`), incremental baseline diffing (`--baseline` fails only on new diagnostics and build errors), rule-prefix/ID filtering (`--rules`), machine-readable JSON output (`--format json`), and merged multi-project/multi-TFM SARIF 2.1.0 (`--sarif`). |
| `dotnet fe audit [dir] [--packages] [--allow-licenses <SPDX,...>] [--lockfile] [--semver] [--aot] [--cve] [--suppressions] [--format text\|json\|sarif]` | Audit `.csproj` / `Directory.Build.props` for Rust-strict build hygiene, pinned package versions, SPDX license allowlists, lockfiles, SemVer validation, NativeAOT readiness, NuGet CVEs, and unjustified `FE*` suppressions (with JSON and SARIF 2.1.0 output). |
| `dotnet fe doctest [path] [--no-md]` | Extract, compile, and run `/// <example><code>` XML doc blocks and fenced ` ```csharp ` Markdown doc-tests (`no_run`, `ignore`, `compile_fail(FE...)`). |
| `dotnet fe test [path] [--no-dotnet-test] [--no-doctest]` | Run `dotnet test` and `dotnet fe doctest` together in a single command. |
| `dotnet fe doc [path] [--output <dir>] [--title <name>] [--logo <file>] [--watch] [--open]` | Generate a searchable static HTML API docs site with Roslyn syntax highlighting, full XML doc rendering, cross-page `<see cref>` links, `<inheritdoc />`, outline sidebar, theme switcher, Mermaid `[Typestate]` graphs, and `--watch` mode. |

| `dotnet fe migrate [path] [--report \| --apply]` | Scan a C# codebase for progressive Ferrous migration opportunities (`async void`, nullable returns, throwing methods, raw `lock`, mutable `static`, sync-over-async `.Result`) and optionally apply safe mechanical upgrades. |
| `dotnet fe bench [path] [--filter <pattern>] [--dry-run]` | Locate and run BenchmarkDotNet suites in Release mode (`cargo bench`-style). |

### IDE Migration Refactorings (`Ferrous.CodeFixes`)

In addition to diagnostic quick-fixes, `Ferrous.CodeFixes` includes on-demand Roslyn `Ctrl+.` refactorings (supported in Visual Studio, VS Code C# Dev Kit, and JetBrains Rider) for migrating existing code method-by-method:

- **Convert throwing method (sync or `async Task<T>`) → `Result<T, string>`** (rewrites return type, `return`, and `throw` statements)
- **Convert nullable-returning method (`T?`, `async Task<T?>`, or expression-bodied) → `Option<T>`** (rewrites `return null;` → `Option.None<T>()`, `return value;` → `Option.Some(value)`, or `Option.FromNullable(...)`)
- **Wrap primitive parameter in `[Newtype(typeof(T))]`** (generates the `readonly partial struct` declaration and updates the parameter)
- **Convert `abstract record` hierarchy → `[DiscriminatedUnion]`** (collapses base + derived records into a zero-boxing union struct)
- **Convert `lock (_gate)` + protected field → `Mutex<T>`** (removes the lock object, wraps the field in `Mutex<T>`, and rewrites `lock` blocks to `using (var guard = _field.Lock())`)
