# Ferrous.Unions

Incremental Roslyn source generators (`IIncrementalGenerator`) for zero-boxing `[DiscriminatedUnion]` structs/records (with exhaustive `Match`, `TryGet*`, structural equality, JSON converters, and automatic **`.NET 11` / C# 15 `[Union]` light-up**), validated `[Newtype]` wrappers (`FE0101`), compile-time `[TypedBuilder]` typestate builders (`FE0102`), zero-allocation `[TryFromEnum]` converters (`FE0103`), fixed-capacity `[InlineVec]` `[InlineArray]` collections (`FE0104`), and `[Instrument]` `ActivitySource` spans.

## Installation

```bash
dotnet add package Ferrous.Unions
```

## Quick Example

```csharp
using Ferrous;

[DiscriminatedUnion]
public readonly partial struct Shape
{
    public static partial Shape Circle(double radius);
    public static partial Shape Rect(double width, double height);
    public static partial Shape Point();
}

// Exhaustive Match works on both .NET 10 and .NET 11
double area = Shape.Circle(3.0).Match(
    onCircle: r => Math.PI * r * r,
    onRect: (w, h) => w * h,
    onPoint: () => 0.0);

// On .NET 11 / C# 15, native exhaustive `switch` lights up automatically!
double areaNet11 = Shape.Circle(3.0) switch
{
    Shape.CircleCase c => Math.PI * c.radius * c.radius,
    Shape.RectCase r => r.width * r.height,
    Shape.PointCase => 0.0,
};
```

See the [Discriminated Unions Guide](https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
