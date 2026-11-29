# Ferrous

Rust quality-of-life primitives, Roslyn source generators, and static analyzers for .NET.

`Ferrous` brings Rust's zero-allocation RAII patterns, `Result<T, TError>` / `Option<T>`, zero-boxing discriminated unions (with seamless `.NET 10` polyfill → `.NET 11` C# 15 native `[Union]` light-up), `#[must_use]` diagnostics, and affine ownership / typestate verification to C#.

## Packages

Install everything at once via the metapackage:

```bash
dotnet add package Ferrous
```

Or pick individual packages a la carte:

| Package | Phase | Status | Description |
| :--- | :---: | :---: | :--- |
| **`Ferrous`** | Meta | Released | Metapackage pulling in all runtime libraries, generators, and analyzers |
| **`Ferrous.Core`** | 1 | Released | Shared attributes (`[MustUse]`, `[DiscriminatedUnion]`, `[Consuming]`, `[ConsumesSelf]`) |
| **`Ferrous.Guard`** | 1 | Released | Zero-allocation `ref struct` scope guards (`ScopeGuard.Defer(...)`) |
| **`Ferrous.Results`** | 1 | Released | Allocation-free `Result<T, TError>` and `Option<T>` |
| **`Ferrous.Unions`** | 2 | Implemented | `IIncrementalGenerator` for zero-boxing discriminated unions (with automatic `.NET 11` C# 15 `[Union]` light-up) |
| **`Ferrous.Annotations`** | 2 | Implemented | Roslyn analyzer (`FE0001`) enforcing `[MustUse]` on methods, constructors, types, and awaited tasks |
| **`Ferrous.Ownership`** | 3 | Planned | CFG-based Roslyn analyzer enforcing move semantics (`[Consuming]`) |
| **`Ferrous.States`** | 3 | Planned | Typestate protocol verification (`[ConsumesSelf]`) |

## Quick Examples

### Scope Guards (`Ferrous.Guard`)

```csharp
using Ferrous.Guard;

// Allocation-free with explicit state (no closure allocation)
using var guard = ScopeGuard.Defer(resource, static r => r.Release());

// Commit / rollback pattern
using var rollback = ScopeGuard.Defer(tx, static t => t.Rollback());
tx.Commit();
rollback.Dismiss();
```

### Results & Options (`Ferrous.Results`)

```csharp
using Ferrous.Results;

Result<int, string> ParsePort(string input) =>
    int.TryParse(input, out int port) && port is > 0 and <= 65535
        ? Result.Ok<int, string>(port)
        : Result.Err<int, string>($"Invalid port: {input}");

string message = ParsePort("8080")
    .Map(p => p + 1)
    .Match(
        onOk: p => $"Listening on {p}",
        onErr: err => $"Error: {err}");
```

### Discriminated Unions (`Ferrous.Unions`)

```csharp
using Ferrous;

[DiscriminatedUnion]
public readonly partial struct Shape
{
    public static partial Shape Circle(double radius);
    public static partial Shape Rect(double width, double height);
    public static partial Shape Point();
}

// Works on .NET 10 and .NET 11 with zero boxing
double area = Shape.Circle(3.0).Match(
    onCircle: r => Math.PI * r * r,
    onRect: (w, h) => w * h,
    onPoint: () => 0.0);

// On .NET 11 / C# 15, native exhaustive `switch` lights up automatically
double areaNet11 = Shape.Circle(3.0) switch
{
    Shape.CircleCase c => Math.PI * c.radius * c.radius,
    Shape.RectCase r => r.width * r.height,
    Shape.PointCase => 0.0,
};
```

### `[MustUse]` Analyzer (`Ferrous.Annotations`)

```csharp
using Ferrous;

[MustUse("Check the error code.")]
int Save() => 0;

Save();     // warning FE0001: Value of 'Save()' must be used: Check the error code.
_ = Save(); // OK (explicit discard)
```

## Target Frameworks

- Runtime packages target `net10.0` and `net11.0` (NativeAOT-compatible and trimmable).
- Roslyn generators and analyzers target `netstandard2.0` per Roslyn host requirements.

## Building & Testing

```bash
dotnet format --verify-no-changes
dotnet build -c Release
dotnet test -c Release
```

See [ROADMAP.md](https://github.com/bradwestness/Ferrous/blob/main/ROADMAP.md) for the full 3-phase plan, [CHANGELOG.md](https://github.com/bradwestness/Ferrous/blob/main/CHANGELOG.md) for release notes, and the [Wiki](https://github.com/bradwestness/Ferrous/wiki) for detailed guides.
