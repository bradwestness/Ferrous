using System.Collections.Immutable;
using System.Globalization;
using Ferrous.Guard;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class PedanticAnalyzerTests
{
    [Fact]
    public async Task NonExhaustiveEnumSwitch_ReportsFE0400()
    {
        const string code = """
            using Ferrous;

            public enum Color { Red, Green, Blue }

            [Exhaustive]
            public enum Direction { North, South }

            public static class Demo
            {
                public static int SwitchExpr(Color c) => c switch
                {
                    Color.Red or Color.Green => 1,
                };

                public static int ExhaustiveWithDiscard(Direction d) => d switch
                {
                    Direction.North => 1,
                    _ => 0,
                };

                public static int SwitchStmt(Color c)
                {
                    switch (c)
                    {
                        case Color.Red:
                            return 1;
                    }

                    return 0;
                }

                public static int NonExhaustiveWithDefaultIsAllowed(Color c) => c switch
                {
                    Color.Red => 1,
                    _ => 0,
                };

                public static int SwitchStmtWithDefaultAndPattern(Color c, int n)
                {
                    switch (n)
                    {
                        case 1: return 1;
                    }

                    switch (c)
                    {
                        case Color.Red or Color.Green:
                            return 1;
                        default:
                            return 0;
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic[] fe400 = [.. diagnostics.Where(d => d.Id == PedanticAnalyzer.ExhaustiveEnumDiagnosticId)];
        Assert.Equal(3, fe400.Length);
        Assert.Contains(fe400, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("'Blue'", StringComparison.Ordinal));
        Assert.Contains(fe400, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("'South'", StringComparison.Ordinal));
        Assert.All(fe400, d =>
        {
            Assert.Contains("help:", d.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.Equal("https://github.com/bradwestness/Ferrous/wiki/Pedantic-Analyzers", d.Descriptor.HelpLinkUri);
        });
    }

    [Fact]
    public async Task UnwrapAndExpectOnResultAndOption_ReportsFE0401()
    {
        const string code = """
            using Ferrous.Results;

            public static class Demo
            {
                public static void Run()
                {
                    var r = Result.Ok<int, string>(1);
                    _ = r.Unwrap();
                    _ = r.Expect("boom");
                    var o = Option.Some(2);
                    _ = o.Unwrap();
                    _ = o.UnwrapOr(0); // OK
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(3, diagnostics.Count(d => d.Id == PedanticAnalyzer.UnwrapUsedDiagnosticId));
    }

    [Fact]
    public async Task ThrowInsideResultOrNoThrowMethod_ReportsFE0402()
    {
        const string code = """
            using System;
            using Ferrous;
            using Ferrous.Results;

            public static class Demo
            {
                public static Result<int, string> Parse(string s)
                {
                    if (s is null) throw new ArgumentNullException(nameof(s));
                    return Result.Ok<int, string>(1);
                }

                [NoThrow]
                public static int SafeCalc(int x) => x < 0 ? throw new InvalidOperationException() : x;

                public static int RegularMethod(int x) => x < 0 ? throw new InvalidOperationException() : x;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(2, diagnostics.Count(d => d.Id == PedanticAnalyzer.ThrowInResultOrNoThrowDiagnosticId));
    }

    [Fact]
    public async Task CapturingClosureInScopeGuardDefer_ReportsFE0403()
    {
        const string code = """
            using Ferrous.Guard;

            public static class Demo
            {
                public static void Run()
                {
                    int counter = 0;
                    using var bad = ScopeGuard.Defer(() => counter++);
                    using var ok = ScopeGuard.Defer(static () => { });
                    using var okStateful = ScopeGuard.Defer(counter, static _ => { });
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == PedanticAnalyzer.CapturingScopeGuardClosureDiagnosticId);
        Assert.Contains("'counter'", diag.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DefaultOrParameterlessNewOfResultOrUnion_ReportsFE0404()
    {
        const string code = """
            using Ferrous;
            using Ferrous.Results;

            [DiscriminatedUnion]
            public readonly partial struct MyUnion { }

            public static class Demo
            {
                public static void Run()
                {
                    Result<int, string> r1 = default;
                    var r2 = new Result<int, string>();
                    MyUnion u1 = default;
                    var u2 = new MyUnion();
                    var ok = Result.Ok<int, string>(1);
                    _ = (r1, r2, u1, u2, ok);
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Equal(4, diagnostics.Count(d => d.Id == PedanticAnalyzer.UninitializedDefaultDiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(ExhaustiveAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ScopeGuard).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Result<,>).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "PedanticTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new PedanticAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
