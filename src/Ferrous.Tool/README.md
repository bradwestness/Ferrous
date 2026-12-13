# Ferrous.Tool (`dotnet fe`)

Cargo-inspired .NET CLI tool for the [Ferrous](https://ferrous.westness.cc/) ecosystem.

## Installation

```bash
dotnet tool install -g Ferrous.Tool
```

## Commands

```bash
# Scan any project/solution without editing .csproj (grouped summary, SARIF baseline diffing, rule filters, JSON)
dotnet fe check --pedantic --summary
dotnet fe check --warn-only --sarif ferrous-baseline.sarif
dotnet fe check --pedantic --baseline ferrous-baseline.sarif --rules FE05,FE0407 --format json

# Expand [DiscriminatedUnion] / [Newtype] generated C# right in your terminal (like `cargo expand`)
dotnet fe expand ./src --type Shape

# Visualize [Typestate] state machines as Mermaid `stateDiagram-v2` (or update Markdown blocks in-place)
dotnet fe graph ./src --format mermaid --write README.md

# Configure .editorconfig with FE* diagnostic severities (`--strict` promotes warnings to errors)
dotnet fe init --strict

# Audit build hygiene, pinned packages, SPDX licenses, lockfile, SemVer validation, NativeAOT, and CVEs
dotnet fe audit . --packages --allow-licenses MIT --lockfile --semver --aot --cve

# Compile and run XML <example><code> and Markdown ```csharp doc-tests (supports no_run, ignore, compile_fail(FE...))
dotnet fe doctest ./src

# Run both `dotnet test` and executable doc-tests together
dotnet fe test .

# Build a zero-config, searchable static HTML API docs site with embedded Mermaid typestate graphs (like `cargo doc`)
dotnet fe doc ./src --output ./docs-site --open
```

See the [CLI Tool Guide](https://github.com/bradwestness/Ferrous/wiki/CLI-Tool) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
