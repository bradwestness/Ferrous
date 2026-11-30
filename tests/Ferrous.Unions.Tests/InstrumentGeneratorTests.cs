using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Ferrous.Unions.Tests;

public sealed partial class InstrumentedService
{
    [Instrument("custom.load_order", SourceName = "Ferrous.Tests.Orders")]
    public partial int LoadOrder(int orderId, string region);

    private static int LoadOrderCore(int orderId, string region) => orderId + region.Length;

    [Instrument(SkipParameters = true)]
    public static partial void Ping();

    private static void PingCore()
    {
    }
}

public sealed class InstrumentGeneratorTests
{
    [Fact]
    public void InstrumentGenerator_EmitsActivitySpanAndTagsParameters()
    {
        var recorded = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Ferrous.Tests.Orders" || source.Name.EndsWith("InstrumentedService", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => recorded.Add(activity),
        };
        ActivitySource.AddActivityListener(listener);

        var svc = new InstrumentedService();
        int result = svc.LoadOrder(42, "us-east");
        InstrumentedService.Ping();

        Assert.Equal(49, result);
        Activity orderSpan = Assert.Single(recorded, static a => a.DisplayName == "custom.load_order");
        Assert.Equal(42, orderSpan.GetTagItem("orderId"));
        Assert.Equal("us-east", orderSpan.GetTagItem("region"));

        Activity pingSpan = Assert.Single(recorded, static a => a.DisplayName == "InstrumentedService.Ping");
        Assert.Empty(pingSpan.TagObjects);
    }

    [Fact]
    public void InstrumentGenerator_InProcessDriver_EmitsExpectedActivitySourceCode()
    {
        const string source = """
            using Ferrous;

            namespace Sample;

            public partial class Worker
            {
                [Instrument("work.run", SourceName = "Sample.Worker")]
                public partial int Execute(int id, string name);

                [Instrument(SkipParameters = true)]
                internal static partial void Reset();
            }

            public readonly partial struct MetricStruct
            {
                [Instrument]
                public partial void Record();
            }
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] refs =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(InstrumentAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Activity).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            "InstrumentDriverTest",
            [tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new InstrumentGenerator());
        GeneratorDriverRunResult runResult = driver.RunGenerators(compilation).GetRunResult();

        Assert.Equal(3, runResult.GeneratedTrees.Length);
        string combined = string.Join("\n", runResult.GeneratedTrees.Select(static t => t.GetText().ToString()));
        Assert.Contains("StartActivity(\"work.run\")", combined, StringComparison.Ordinal);
        Assert.Contains("SetTag(\"id\", id)", combined, StringComparison.Ordinal);
        Assert.Contains("ResetCore()", combined, StringComparison.Ordinal);
        Assert.Contains("RecordCore()", combined, StringComparison.Ordinal);
    }
}
