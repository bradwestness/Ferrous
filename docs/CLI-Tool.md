# CLI Tool (`dotnet fe`)

Install **`Ferrous.Tool`** as a global or local .NET tool:

```bash
dotnet tool install -g Ferrous.Tool
```

## Commands

### `dotnet fe expand <path> [--type <Name>]`
Runs `Ferrous.Unions` on C# files and prints the generated `.g.cs` output directly to stdout (like Rust's `cargo expand`).

### `dotnet fe graph <path> [--format mermaid|text]`
Scans C# sources for `[Typestate]` types and `[ConsumesSelf]` transitions, outputs a Mermaid `stateDiagram-v2` (or plain text), and flags unreachable non-initial states.

### `dotnet fe init [dir] [--strict]`
Configures `.editorconfig` with `FE0001`–`FE0404` severities. Pass `--strict` to elevate warnings to `error`.

### `dotnet fe audit [dir]`
Audits `.csproj` and `Directory.Build.props` files for Rust-strict hygiene (`Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel`, and `Ferrous` references).
