using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Ferrous.Unions.Tests;

[Newtype(typeof(Guid))]
public readonly partial struct UserId;

[Newtype(typeof(int))]
public readonly partial struct PortNumber
{
    private static bool TryValidate(int value, out string error)
    {
        if (value is >= 1 and <= 65535)
        {
            error = string.Empty;
            return true;
        }

        error = $"Port {value} out of range";
        return false;
    }
}

public readonly record struct IoErr(string Path);

[DiscriminatedUnion]
public readonly partial struct AppError
{
    [ErrorMessage("I/O failure at {err}")]
    public static partial AppError Io(IoErr err);

    [ErrorMessage("Invalid port {port}")]
    public static partial AppError BadPort(int port);

    public static partial AppError Unknown();
}

[DiscriminatedUnion(GenerateJsonConverter = true)]
public readonly partial struct JsonShape
{
    public static partial JsonShape Circle(double radius);

    public static partial JsonShape Point();
}

[DiscriminatedUnion(GenerateJsonConverter = true)]
public abstract partial record JsonExpr
{
    public static partial JsonExpr Lit(int value);

    public static partial JsonExpr Neg(JsonExpr inner);
}

public sealed class NewtypeAndJsonTests
{
    [Fact]
    public void Newtype_GuidAndInt_SupportsEqualityComparisonParsingFormattingAndJson()
    {
        Guid g1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid g2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var id1 = UserId.From(g1);
        var id1Copy = new UserId(g1);
        var id2 = UserId.From(g2);

        Assert.Equal(id1, id1Copy);
        Assert.True(id1 == id1Copy);
        Assert.True(id1 != id2);
        Assert.Equal(id1.GetHashCode(), id1Copy.GetHashCode());
        Assert.True(id1.CompareTo(id2) < 0);
        Assert.Equal(id1, UserId.Parse(g1.ToString(), CultureInfo.InvariantCulture));
        Assert.True(UserId.TryParse(g2.ToString(), CultureInfo.InvariantCulture, out UserId parsed));
        Assert.Equal(id2, parsed);
        Assert.False(UserId.TryParse("not-a-guid", CultureInfo.InvariantCulture, out _));

        Span<char> buf = stackalloc char[64];
        Assert.True(id1.TryFormat(buf, out int written, default, CultureInfo.InvariantCulture));
        Assert.Equal(g1.ToString(), buf[..written].ToString());

        string json = JsonSerializer.Serialize(id1);
        Assert.Equal($"\"{g1}\"", json);
        Assert.Equal(id1, JsonSerializer.Deserialize<UserId>(json));

        var port = new PortNumber(8080);
        string portJson = JsonSerializer.Serialize(port);
        Assert.Equal("8080", portJson);
        Assert.Equal(port, JsonSerializer.Deserialize<PortNumber>(portJson));

        Assert.True(PortNumber.TryCreate(443, out PortNumber validPort, out _));
        Assert.Equal(443, validPort.Value);
        Assert.False(PortNumber.TryCreate(70000, out _, out string portErr));
        Assert.Contains("70000", portErr, StringComparison.Ordinal);

        // thiserror-style [ErrorMessage] and implicit From conversion
        AppError fromIo = new IoErr("/etc/hosts");
        Assert.Contains("/etc/hosts", fromIo.FormatError(), StringComparison.Ordinal);
        AppError fromPort = 99999;
        Assert.Equal("Invalid port 99999", fromPort.FormatError());
        Assert.Equal("Unknown", AppError.Unknown().FormatError());
    }

    [Fact]
    public void DiscriminatedUnion_GenerateJsonConverter_RoundTripsStructAndRecordUnions()
    {
        JsonShape circle = JsonShape.Circle(3.5);
        string circleJson = JsonSerializer.Serialize(circle);
        Assert.Contains("\"$type\":\"Circle\"", circleJson, StringComparison.Ordinal);
        Assert.Equal(circle, JsonSerializer.Deserialize<JsonShape>(circleJson));

        JsonShape point = JsonShape.Point();
        string pointJson = JsonSerializer.Serialize(point);
        Assert.Equal("{\"$type\":\"Point\"}", pointJson);
        Assert.Equal(point, JsonSerializer.Deserialize<JsonShape>(pointJson));

        JsonExpr expr = JsonExpr.Neg(JsonExpr.Lit(42));
        string exprJson = JsonSerializer.Serialize(expr);
        Assert.Contains("\"$type\":\"Neg\"", exprJson, StringComparison.Ordinal);
        JsonExpr? roundTripped = JsonSerializer.Deserialize<JsonExpr>(exprJson);
        Assert.Equal(expr, roundTripped);
    }

    [Fact]
    public void NewtypeGenerator_InvalidDeclarations_ReportFE0101()
    {
        const string source = """
            using System;
            using Ferrous;

            [Newtype(typeof(Guid))]
            public readonly struct MissingPartial;

            [Newtype(typeof(Guid))]
            public partial struct MissingReadOnly;
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] refs =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(NewtypeAttribute).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            "NewtypeInvalidTests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new NewtypeGenerator());
        driver = driver.RunGenerators(compilation);
        GeneratorDriverRunResult result = driver.GetRunResult();

        Assert.Equal(2, result.Diagnostics.Count(d => d.Id == NewtypeGenerator.InvalidNewtypeDiagnosticId));
    }

    [Fact]
    public void Generators_InProcessDriver_EmitNewtypeAndUnionJsonConverters()
    {
        const string source = """
            using System;
            using Ferrous;

            namespace Sample;

            [Newtype(typeof(Guid))]
            public readonly partial struct SampleId;

            [Newtype(typeof(string), AllowDefault = true, GenerateJsonConverter = true)]
            internal readonly partial struct SampleTag;

            [Newtype(typeof(int))]
            public readonly partial struct SamplePort
            {
                private static bool TryValidate(int v, out string err) { err = ""; return v > 0; }
            }

            [DiscriminatedUnion(GenerateJsonConverter = true)]
            public readonly partial struct SampleShape
            {
                [ErrorMessage("Circle r={r}")]
                public static partial SampleShape Circle(double r);
                public static partial SampleShape Empty();
            }

            [DiscriminatedUnion(GenerateJsonConverter = true)]
            public abstract partial record SampleExpr
            {
                public static partial SampleExpr Lit(int v);
                public static partial SampleExpr Add(SampleExpr a, SampleExpr b);
            }
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] refs =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(NewtypeAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JsonSerializer).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            "InProcessGenTests",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new NewtypeGenerator(),
            new DiscriminatedUnionGenerator());
        driver = driver.RunGenerators(compilation);
        GeneratorDriverRunResult result = driver.GetRunResult();

        Assert.Empty(result.Diagnostics);
        Assert.Equal(5, result.GeneratedTrees.Length);
        string combined = string.Join("\n", result.GeneratedTrees.Select(static t => t.GetText().ToString()));
        Assert.Contains("SampleIdJsonConverter", combined, StringComparison.Ordinal);
        Assert.Contains("SampleTagJsonConverter", combined, StringComparison.Ordinal);
        Assert.Contains("SampleShapeJsonConverter", combined, StringComparison.Ordinal);
        Assert.Contains("SampleExprJsonConverter", combined, StringComparison.Ordinal);
        Assert.Contains("FormatError()", combined, StringComparison.Ordinal);
        Assert.Contains("TryCreate(", combined, StringComparison.Ordinal);
    }
}
