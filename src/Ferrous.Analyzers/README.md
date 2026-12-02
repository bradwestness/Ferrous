# Ferrous.Analyzers

Zero-runtime-dependency Roslyn analyzer & code-fix bundle for the [Ferrous](https://github.com/bradwestness/Ferrous) suite.

Designed for **library authors** and teams who want Ferrous's compile-time diagnostics and IDE quick-fixes without taking a runtime dependency or shipping any Ferrous assemblies to downstream consumers.

## Installation

```bash
dotnet add package Ferrous.Analyzers
```

Because `Ferrous.Analyzers` is marked as a `DevelopmentDependency` (`PrivateAssets="all"`), NuGet excludes it from your library's `.nuspec` and copies zero Ferrous DLLs to your build output.

## What's Included

- **Ferrous.Pedantic** (`FE0400`–`FE0446`): Clippy-style safety, performance, AOT, globalization, and memory-safety rules (works on plain C# with no attributes required).
- **Ferrous.Concurrency.Analyzers** (`FE0500`–`FE0508`): Mutable static state, lock-across-`await`, lock-order deadlocks, `ValueTask` misuse, cancellation propagation, and `[ThreadConfined]` checks.
- **Ferrous.Annotations** (`FE0001`), **Ferrous.Ownership** (`FE0200`–`FE0204`), **Ferrous.States** (`FE0300`–`FE0303`), and **Ferrous.CodeFixes** (IDE quick-fixes).

## Strict Pedantic Preset

Enable the full pedantic preset in `Directory.Build.props` or your `.csproj`:

```xml
<PropertyGroup>
  <FerrousPedantic>true</FerrousPedantic>
</PropertyGroup>
```

## Optional Embedded Internal Attributes

If you also want to use `[MustUse]`, `[NoAlloc]`, `[NoThrow]`, `[NoDefault]`, `[Closed]`, `[Exhaustive]`, `[Checked]`, `[Immutable]`, `[ThreadConfined]`, `[Consuming]`, `[ConsumesSelf]`, `[Borrow]`, `[BorrowMut]`, or `[Typestate]` internally without referencing `Ferrous.Core`:

```xml
<PropertyGroup>
  <FerrousEmbedAttributes>true</FerrousEmbedAttributes>
</PropertyGroup>
```

The bundled source generator emits `internal` copies of those attributes into your assembly (automatically skipped if `Ferrous.Core` is referenced).

## Zero-Touch CLI Alternative

Want to run Ferrous analyzers in CI without editing `.csproj` files at all? Install `Ferrous.Tool` and run:

```bash
dotnet fe check --pedantic
```

See the [Ferrous documentation](https://github.com/bradwestness/Ferrous/wiki) for full rule documentation.
