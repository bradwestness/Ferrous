# Discriminated Unions (`Ferrous.Unions`)

`Ferrous.Unions` is an incremental Roslyn source generator (`IIncrementalGenerator`) that turns a `[DiscriminatedUnion]` `partial struct` into a zero-boxing tagged union.

## Declaring a Union

Declare your variants as `static partial` factory methods returning the union type:

```csharp
using Ferrous;

[DiscriminatedUnion]
public readonly partial struct Shape
{
    public static partial Shape Circle(double radius);
    public static partial Shape Rect(double width, double height);
    public static partial Shape Point();
}
```

Duplicate payload types work cleanly without hand-written wrapper types:

```csharp
[DiscriminatedUnion]
public readonly partial struct Dimension
{
    public static partial Dimension Width(int pixels);
    public static partial Dimension Height(int pixels);
}
```

## Generated API

For every `[DiscriminatedUnion]` struct, the generator emits:

- `Kind` enum (`Uninitialized = 0`, plus one value per variant) and `Tag` property
- `IsUninitialized` and `Is<Variant>` boolean properties
- `TryGet<Variant>(out ...)` payload extractors
- Exhaustive `Match<TResult>(...)` and `void Match(...)`
- Structural equality (`IEquatable<T>`, `Equals`, `GetHashCode`, `==`, `!=`) and `ToString()`
- **Automatic `.NET 11+` / C# 15 `[Union]` light-up:** When `System.Runtime.CompilerServices.UnionAttribute` is present in the target compilation, `[Union]` and `HasValue` are emitted automatically.
