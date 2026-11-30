# Ferrous.Tool (`dotnet fe`)

Cargo-inspired .NET CLI tool for the [Ferrous](https://github.com/bradwestness/Ferrous) ecosystem.

## Installation

```bash
dotnet tool install -g Ferrous.Tool
```

## Commands

```bash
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

See the [CLI Tool Guide](https://github.com/bradwestness/Ferrous/wiki/CLI-Tool) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
