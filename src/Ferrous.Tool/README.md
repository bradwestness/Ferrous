# Ferrous.Tool (`dotnet fe`)

Cargo-inspired .NET CLI tool for the [Ferrous](https://github.com/bradwestness/Ferrous) ecosystem.

## Installation

```bash
dotnet tool install -g Ferrous.Tool
```

## Commands

```bash
# Expand [DiscriminatedUnion] generated C# right in your terminal (like `cargo expand`)
dotnet fe expand ./src --type Shape

# Visualize [Typestate] state machines as Mermaid `stateDiagram-v2` and detect unreachable states
dotnet fe graph ./src --format mermaid

# Configure .editorconfig with FE* diagnostic severities (`--strict` promotes warnings to errors)
dotnet fe init --strict

# Audit project hygiene (Nullable, TreatWarningsAsErrors, AnalysisLevel, Ferrous)
dotnet fe audit .
```

See the [CLI Tool Guide](https://github.com/bradwestness/Ferrous/wiki/CLI-Tool) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
