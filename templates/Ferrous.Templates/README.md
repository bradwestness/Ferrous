# Ferrous.Templates

`dotnet new` project template pre-wired with Rust-grade .NET safety defaults:

- `Ferrous` metapackage (all runtime primitives, generators, and analyzers)
- `<FerrousPedantic>true</FerrousPedantic>`
- `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>latest-recommended</AnalysisLevel>`
- Central Package Management (`Directory.Packages.props`) + `<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>`
- `<IsAotCompatible>true</IsAotCompatible>` and `<IsTrimmable>true</IsTrimmable>`

## Usage

```bash
dotnet new install Ferrous.Templates
dotnet new ferrous -n MyApp
cd MyApp
dotnet run
```
