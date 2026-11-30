# Testing, Doc-Tests & Static API Docs

Ferrous brings Rust's testing and documentation workflow (`trybuild`, `cargo test --doc`, `cargo doc`, and `cargo new`) to .NET.

## `Ferrous.Testing`

Install in your test project:

```bash
dotnet add package Ferrous.Testing
```

### Compile-Fail Testing (`CompileAssert`)

Verify that invalid usages of `[Typestate]`, `[Consuming]`, `[BorrowMut]`, `[NoDefault]`, or `[Closed]` fail compilation with specific `FE*` diagnostics:

```csharp
using Ferrous.Testing;

CompileAssert.Fails("""
    using Ferrous;
    public static class Demo
    {
        public static void Take([Consuming] string s) { }
        public static void Run()
        {
            var buf = "payload";
            Take(buf);
            _ = buf.Length;
        }
    }
    """, "FE0200");
```

### Framework-Agnostic `Result` & `Option` Assertions

Works with xUnit, NUnit, MSTest, and TUnit:

```csharp
int port = ParsePort("8080").AssertOk();
string err = ParsePort("abc").AssertErr();
string name = FindUser(1).AssertSome();
FindUser(999).AssertNone();
```

### Zero-Allocation Assertions (`AllocAssert`)

Unit-test companion to `[NoAlloc]`:

```csharp
int sum = AllocAssert.Zero(static () => Result.Ok<int, string>(41).Map(static x => x + 1).UnwrapOr(0));
```

## Executable Doc-Tests (`dotnet fe doctest` & `dotnet fe test`)

Run all `/// <example><code>` XML doc blocks and fenced ` ```csharp ` Markdown snippets:

```bash
dotnet fe doctest ./src
dotnet fe test .
```

Supported directives: `no_run`, `ignore`, `compile_fail`, and `compile_fail(FE0200)`.

## Zero-Config Static API Docs (`dotnet fe doc`)

Generate a searchable static HTML API docs site with `[DiscriminatedUnion]` variant tables, `[Newtype]` wrapper cards, and embedded Mermaid `[Typestate]` graphs:

```bash
dotnet fe doc ./src --output ./docs-site --open
```

## Supply-Chain Hygiene & Project Template

```bash
# Audit lockfiles, SemVer validation, NativeAOT readiness, and NuGet CVEs
dotnet fe audit . --packages --allow-licenses MIT --lockfile --semver --aot --cve

# Scaffold a new strict Ferrous project
dotnet new install Ferrous.Templates
dotnet new ferrous -n MyApp
```
