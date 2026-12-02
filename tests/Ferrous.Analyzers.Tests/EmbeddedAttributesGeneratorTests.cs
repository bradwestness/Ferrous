using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Ferrous.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Analyzers.Tests;

public sealed class EmbeddedAttributesGeneratorTests
{
    [Fact]
    public void Generator_DoesNotEmit_WhenPropertyNotSet()
    {
        GeneratorDriverRunResult result = RunGenerator(
            "namespace Demo { public static class C { } }",
            embedAttributes: null,
            includeFerrousCore: false);

        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void Generator_DoesNotEmit_WhenPropertyIsFalse()
    {
        GeneratorDriverRunResult result = RunGenerator(
            "namespace Demo { public static class C { } }",
            embedAttributes: "false",
            includeFerrousCore: false);

        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void Generator_SkipsEmission_WhenFerrousCoreIsReferenced()
    {
        GeneratorDriverRunResult result = RunGenerator(
            "namespace Demo { public static class C { } }",
            embedAttributes: "true",
            includeFerrousCore: true);

        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public async Task Generator_EmitsInternalAttributes_AndEnablesAnalyzersWithoutFerrousCore()
    {
        const string source = """
            using Ferrous;

            namespace Demo;

            public static class Lib
            {
                [MustUse("check the token")]
                public static int Compute() => 42;

                public static void Caller()
                {
                    Compute();
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation(source, includeFerrousCore: false);
        var generator = new EmbeddedAttributesGenerator();
        var optionsProvider = new InMemoryAnalyzerConfigOptionsProvider(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["build_property.FerrousEmbedAttributes"] = "true",
            });

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            optionsProvider: optionsProvider);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        GeneratorDriverRunResult runResult = driver.GetRunResult();
        Assert.Single(runResult.GeneratedTrees);

        ImmutableArray<Diagnostic> compileDiagnostics = outputCompilation.GetDiagnostics();
        Assert.DoesNotContain(compileDiagnostics, static d => d.Severity == DiagnosticSeverity.Error);

        INamedTypeSymbol? mustUseSymbol = outputCompilation.GetTypeByMetadataName("Ferrous.MustUseAttribute");
        Assert.NotNull(mustUseSymbol);
        Assert.Equal(Accessibility.Internal, mustUseSymbol.DeclaredAccessibility);

        CompilationWithAnalyzers withAnalyzers = outputCompilation.WithAnalyzers([new MustUseAnalyzer()]);
        ImmutableArray<Diagnostic> analyzerDiagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Assert.Contains(analyzerDiagnostics, static d => d.Id == "FE0001");
    }

    private static GeneratorDriverRunResult RunGenerator(
        string source,
        string? embedAttributes,
        bool includeFerrousCore)
    {
        CSharpCompilation compilation = CreateCompilation(source, includeFerrousCore);
        var generator = new EmbeddedAttributesGenerator();
        var globalOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (embedAttributes is not null)
        {
            globalOptions["build_property.FerrousEmbedAttributes"] = embedAttributes;
        }

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            optionsProvider: new InMemoryAnalyzerConfigOptionsProvider(globalOptions));

        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }

    private static CSharpCompilation CreateCompilation(string source, bool includeFerrousCore)
    {
        List<MetadataReference> references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ExcludeFromCodeCoverageAttribute).Assembly.Location),
        ];

        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string systemRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
        if (File.Exists(systemRuntime))
        {
            references.Add(MetadataReference.CreateFromFile(systemRuntime));
        }

        if (includeFerrousCore)
        {
            references.Add(MetadataReference.CreateFromFile(typeof(MustUseAttribute).Assembly.Location));
        }

        return CSharpCompilation.Create(
            "EmbeddedAttrTestAssembly",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private sealed class InMemoryAnalyzerConfigOptionsProvider(
        Dictionary<string, string> globalOptions) : AnalyzerConfigOptionsProvider
    {
        private readonly InMemoryAnalyzerConfigOptions _global = new(globalOptions);
        private readonly InMemoryAnalyzerConfigOptions _empty = new([]);

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _empty;
    }

    private sealed class InMemoryAnalyzerConfigOptions(
        Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
            => values.TryGetValue(key, out value);
    }
}
