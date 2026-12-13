# Getting Started

Adopt Ferrous progressively—start with a zero-touch CLI scan, add zero-dependency IDE analyzers, and pull in the full runtime suite whenever you're ready.

## Step 1: Try It With Zero Changes (`dotnet fe check`)

Install **`Ferrous.Tool`** and scan any existing `.NET` project or solution without modifying a single `.csproj`:

```bash
dotnet tool install -g Ferrous.Tool
dotnet fe check --pedantic --summary

# Or adopt incrementally on a legacy repo (fail CI only on newly introduced diagnostics):
dotnet fe check --warn-only --sarif ferrous-baseline.sarif
dotnet fe check --pedantic --baseline ferrous-baseline.sarif
```

This injects all Ferrous Roslyn analyzers (`FE0001`–`FE0508`) into `dotnet build` so you can immediately see concurrency, resource-leak, memory-safety, and AOT hazards—ideal for evaluating Ferrous or adding a CI gate.

To wire this directly into GitHub Actions with automatic PR triage summaries and GitHub Code Scanning SARIF annotations (still zero `.csproj` changes):

```yaml
- uses: bradwestness/Ferrous@main
  with:
    pedantic: 'true'
    # baseline: ferrous-baseline.sarif   # optional: fail only on new findings
```

## Step 2: Add IDE Squiggles & Quick-Fixes With Zero Runtime Dependencies (`Ferrous.Analyzers`)

Ready for real-time IDE diagnostics and `Ctrl+.` code fixes without shipping any Ferrous DLLs to downstream consumers (ideal for NuGet libraries)?

```bash
dotnet add package Ferrous.Analyzers
# Or configure repo-wide in Directory.Build.props:
dotnet fe init --analyzers-only --strict
```

`Ferrous.Analyzers` is marked `DevelopmentDependency=true` (`PrivateAssets="all"`), so NuGet omits it from your library's `.nuspec` and copies zero Ferrous assemblies to `bin/`. Optionally enable `<FerrousEmbedAttributes>true</FerrousEmbedAttributes>` to emit `internal` copies of `[MustUse]`, `[NoAlloc]`, `[Closed]`, `[ThreadConfined]`, `[Consuming]`, etc. without referencing `Ferrous.Core`.

## Step 3: Adopt the Full Suite (`Ferrous` or `dotnet new ferrous`)

When you want Ferrous's zero-allocation runtime primitives (`Result<T, E>`, `Option<T>`, `Mutex<T>`, `TaskScope`, `ScopeGuard`) and source generators (`[DiscriminatedUnion]`, `[Newtype]`, `[TypedBuilder]`, `[TryFromEnum]`, `[InlineVec]`):

```bash
# Add to an existing project
dotnet add package Ferrous

# Or pick individual packages a la carte
dotnet add package Ferrous.Guard
dotnet add package Ferrous.Results
dotnet add package Ferrous.Unions
dotnet add package Ferrous.Testing   # in test projects
```

Or scaffold a brand-new project pre-wired with `Ferrous`, `<FerrousPedantic>true</FerrousPedantic>`, Central Package Management, lockfiles, and NativeAOT readiness:

```bash
dotnet new install Ferrous.Templates
dotnet new ferrous -n MyApp
cd MyApp
dotnet run
```

To enable the full Clippy-style strict preset in your `.csproj` or `Directory.Build.props`:

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```

## More CLI Commands (`dotnet fe`)

```bash
dotnet fe init --strict
dotnet fe audit .
dotnet fe doc ./src --output ./docs-site --open
```

## Target Frameworks

- Runtime packages target `net10.0` and `net11.0`, are **NativeAOT-compatible** and **trimmable**, and carry zero third-party dependencies.
- All `net11.0` targets compile with `.NET 11` runtime async (`runtime-async=on`) and automatically light up C# 15 `[Union]` and `closed` (`IsClosedTypeAttribute`) metadata.
- `Ferrous.Core` additionally targets `netstandard2.0` so Roslyn generators and analyzers share attribute contracts directly.
