using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Ferrous.Unions.Tests;

[DiscriminatedUnion]
public readonly partial struct Shape
{
    public static partial Shape Circle(double radius);
    public static partial Shape Rect(double width, double height);
    public static partial Shape Point();
}

[DiscriminatedUnion]
public readonly partial struct Dimension
{
    public static partial Dimension Width(int pixels);
    public static partial Dimension Height(int pixels);
}

public sealed class DiscriminatedUnionTests
{
    [Fact]
    public void GeneratedUnion_SupportsFactoryTagTryGetAndMatch()
    {
        Shape circle = Shape.Circle(3.0);
        Shape rect = Shape.Rect(4.0, 5.0);
        Shape point = Shape.Point();

        Assert.Equal(Shape.Kind.Circle, circle.Tag);
        Assert.True(circle.IsCircle);
        Assert.False(circle.IsRect);
        Assert.False(circle.IsPoint);
        Assert.False(circle.IsUninitialized);

        Assert.True(circle.TryGetCircle(out double r));
        Assert.Equal(3.0, r);
        Assert.False(circle.TryGetRect(out _, out _));

        Assert.True(rect.TryGetRect(out double w, out double h));
        Assert.Equal(4.0, w);
        Assert.Equal(5.0, h);

        Assert.True(point.IsPoint);

        double circleArea = circle.Match(
            onCircle: radius => Math.PI * radius * radius,
            onRect: (width, height) => width * height,
            onPoint: () => 0.0);
        Assert.Equal(Math.PI * 9.0, circleArea, precision: 6);

        double rectArea = rect.Match(
            onCircle: radius => Math.PI * radius * radius,
            onRect: (width, height) => width * height,
            onPoint: () => 0.0);
        Assert.Equal(20.0, rectArea);

        string visited = string.Empty;
        point.Match(
            onCircle: _ => visited = "circle",
            onRect: (_, _) => visited = "rect",
            onPoint: () => visited = "point");
        Assert.Equal("point", visited);
    }

    [Fact]
    public void GeneratedUnion_DistinguishesDuplicatePayloadTypesAndSupportsEquality()
    {
        Dimension width = Dimension.Width(100);
        Dimension height = Dimension.Height(100);

        Assert.NotEqual(width, height);
        Assert.True(width != height);
        Assert.Equal(Dimension.Width(100), width);
        Assert.True(width == Dimension.Width(100));
        Assert.True(width.Equals((object)Dimension.Width(100)));
        Assert.False(width.Equals("nope"));
        Assert.Equal(width.GetHashCode(), Dimension.Width(100).GetHashCode());
        Assert.Equal("Width(100)", width.ToString());
        Assert.Equal("Height(100)", height.ToString());
        Assert.Equal("Point", Shape.Point().ToString());
    }

    [Fact]
    public void DefaultUninitializedUnion_ThrowsOnMatch()
    {
        Shape uninitialized = default;

        Assert.True(uninitialized.IsUninitialized);
        Assert.Equal("Uninitialized", uninitialized.ToString());
        Assert.Equal(default(Shape), uninitialized);
        Assert.Throws<InvalidOperationException>(() => uninitialized.Match(_ => 1, (_, _) => 2, () => 3));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Match(_ => { }, (_, _) => { }, () => { }));
    }

    [Fact]
    public void Generator_ReportsFE0100_OnInvalidDeclarations()
    {
        const string invalidCode = """
            using Ferrous;

            [DiscriminatedUnion]
            public partial struct EmptyUnion { }

            [DiscriminatedUnion]
            public struct NonPartialUnion
            {
            }

            [DiscriminatedUnion]
            public partial record ClassUnion;
            """;

        GeneratorDriverRunResult result = RunGenerator(invalidCode);

        Assert.Equal(3, result.Diagnostics.Count(d => d.Id == DiscriminatedUnionGenerator.InvalidUnionDiagnosticId));
    }

    [Fact]
    public void Generator_LightsUpNativeUnionAttribute_WhenAvailableInCompilation()
    {
        const string codeWithNativeUnion = """
            namespace System.Runtime.CompilerServices
            {
                [System.AttributeUsage(System.AttributeTargets.Struct | System.AttributeTargets.Class)]
                public sealed class UnionAttribute : System.Attribute { }
            }

            namespace Sample
            {
                using Ferrous;

                [DiscriminatedUnion]
                public readonly partial struct Status
                {
                    public static partial Status Ok(int code);
                    public static partial Status Failed();
                }
            }
            """;

        GeneratorDriverRunResult result = RunGenerator(codeWithNativeUnion);

        Assert.Empty(result.Diagnostics);
        string generated = Assert.Single(result.GeneratedTrees).GetText().ToString();
        Assert.Contains("[global::System.Runtime.CompilerServices.Union]", generated, StringComparison.Ordinal);
        Assert.Contains("public bool HasValue => _tag != Kind.Uninitialized;", generated, StringComparison.Ordinal);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public void Net11_NativeCSharp15UnionSwitchIsExhaustive()
    {
        Shape circle = new Shape.CircleCase(3.0);
        Shape rect = Shape.Rect(4.0, 5.0);
        Shape point = Shape.Point();

        Assert.True(circle.HasValue);
        Assert.True(circle.TryGetValue(out Shape.CircleCase circleCase));
        Assert.Equal(3.0, circleCase.radius);

        static double Area(Shape shape) => shape switch
        {
            Shape.CircleCase c => Math.PI * c.radius * c.radius,
            Shape.RectCase r => r.width * r.height,
            Shape.PointCase => 0.0,
        };

        Assert.Equal(Math.PI * 9.0, Area(circle), precision: 6);
        Assert.Equal(20.0, Area(rect));
        Assert.Equal(0.0, Area(point));
    }
#endif

    private static GeneratorDriverRunResult RunGenerator(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(DiscriminatedUnionAttribute).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "UnionGeneratorTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DiscriminatedUnionGenerator());
        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }
}
