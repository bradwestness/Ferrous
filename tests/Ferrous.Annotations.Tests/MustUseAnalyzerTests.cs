using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Ferrous.Guard;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Annotations.Tests;

public sealed class MustUseAnalyzerTests
{
    [Fact]
    public async Task MethodWithMustUse_IgnoredResult_ReportsFE0001()
    {
        const string code = """
            using Ferrous;

            public static class Demo
            {
                [MustUse("Check the error code.")]
                public static int Compute() => 42;

                public static void Run()
                {
                    Compute();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == MustUseAnalyzer.DiagnosticId);
        string msg = diag.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("note: Check the error code.", msg, StringComparison.Ordinal);
        Assert.Contains("help:", msg, StringComparison.Ordinal);
        Assert.Equal("https://github.com/bradwestness/Ferrous/wiki/MustUse-Analyzer", diag.Descriptor.HelpLinkUri);
    }

    [Fact]
    public async Task MethodWithMustUse_AssignedOrDiscarded_ReportsNoDiagnostic()
    {
        const string code = """
            using Ferrous;

            public static class Demo
            {
                [MustUse]
                public static int Compute() => 42;

                public static void Run()
                {
                    int x = Compute();
                    _ = Compute();
                    _ = x;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.DoesNotContain(diagnostics, d => d.Id == MustUseAnalyzer.DiagnosticId);
    }

    [Fact]
    public async Task ResultAndOptionReturnType_Ignored_ReportsFE0001()
    {
        const string code = """
            using Ferrous.Results;

            public static class Demo
            {
                public static Result<int, string> Parse() => Result.Ok<int, string>(1);
                public static Option<int> Find() => Option.Some(1);

                public static void Run()
                {
                    Parse();
                    Find();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == MustUseAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task ScopeGuardDefer_Ignored_ReportsFE0001()
    {
        const string code = """
            using Ferrous.Guard;

            public static class Demo
            {
                public static void Run()
                {
                    ScopeGuard.Defer(() => { });
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == MustUseAnalyzer.DiagnosticId);
    }

    [Fact]
    public async Task AwaitedTaskOfMustUseType_Ignored_ReportsFE0001()
    {
        const string code = """
            using System.Threading.Tasks;
            using Ferrous.Results;

            public static class Demo
            {
                public static Task<Result<int, string>> FetchAsync() =>
                    Task.FromResult(Result.Ok<int, string>(1));

                public static ValueTask<Option<int>> LookupAsync() =>
                    ValueTask.FromResult(Option.Some(1));

                public static async Task RunAsync()
                {
                    await FetchAsync();
                    await LookupAsync();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == MustUseAnalyzer.DiagnosticId));
    }

    [Fact]
    public async Task ConstructorAndTypeWithMustUse_Ignored_ReportsFE0001()
    {
        const string code = """
            using Ferrous;

            [MustUse("Keep the token.")]
            public sealed class Token { }

            public sealed class Handle
            {
                [MustUse("Dispose the handle.")]
                public Handle() { }
            }

            public static class Demo
            {
                public static void Run()
                {
                    new Token();
                    new Handle();
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == MustUseAnalyzer.DiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(MustUseAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ScopeGuard).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Result<,>).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "MustUseTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new MustUseAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
