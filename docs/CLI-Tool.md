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
   ```
   Generates `.editorconfig` entries for all `FE0001`–`FE0501` rules (elevating warnings to `error` when `--strict` is passed) and is idempotent on re-runs.

2. **Enforce build hygiene in CI:**
   ```bash
   dotnet fe audit .
   ```
   Verifies every `.csproj` / `Directory.Build.props` has `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>`, and a `Ferrous` reference—exiting non-zero if any project drifts.

3. **Generate & verify typestate diagrams:**
   ```bash
   dotnet fe graph src/
   ```
   Scans `[Typestate]` (`IsInitial`, `IsTerminal`) and `[ConsumesSelf]` declarations, emits a Mermaid `stateDiagram-v2` (including `[*] --> Initial` and `Terminal --> [*]`), and warns about unreachable non-initial states *and* non-terminal dead-end states.

4. **Inspect generated union code (like `cargo expand`):**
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
| `dotnet fe init [dir] [--strict]` | Write `FE0001`–`FE0502` `.editorconfig` rules (`--strict` elevates warnings to `error`). |
| `dotnet fe audit [dir] [--packages] [--allow-licenses <SPDX,...>]` | Audit `.csproj` / `Directory.Build.props` for Rust-strict build hygiene, pinned package versions, and SPDX license allowlists. |
