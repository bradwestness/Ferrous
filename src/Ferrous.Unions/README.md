# Ferrous.Unions

Incremental Roslyn source generator (`IIncrementalGenerator`) for zero-boxing discriminated unions in .NET—with exhaustive `Match`, `TryGet*`, structural equality, duplicate payload type support, and automatic **`.NET 11` / C# 15 `[Union]` light-up** for native exhaustive `switch` expressions.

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

See the [Discriminated Unions Guide](https://github.com/bradwestness/Ferrous/wiki/Discriminated-Unions) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
