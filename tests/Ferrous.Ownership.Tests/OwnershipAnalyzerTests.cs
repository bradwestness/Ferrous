using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Ownership.Tests;

public sealed class OwnershipAnalyzerTests
{
    [Fact]
    public async Task ConsumingParameter_UseAfterMove_ReportsFE0200()
    {
        const string code = """
            using Ferrous;

            public sealed class Buffer
            {
                public int Length { get; set; }
            }

            public static class Demo
            {
                public static void Send([Consuming] Buffer buf) { }

                public static void Run()
                {
                    var buf = new Buffer();
                    Send(buf);
                    _ = buf.Length;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterMoveDiagnosticId);
    }

    [Fact]
    public async Task ConsumesSelf_UseAfterTransition_ReportsFE0200()
    {
        const string code = """
            using Ferrous;

            public sealed class Draft
            {
                public string Title { get; set; } = "";

                [ConsumesSelf]
                public Published Publish() => new Published();
            }

            public sealed class Published { }

            public static class Demo
            {
                public static void Run()
                {
                    var draft = new Draft();
                    var published = draft.Publish();
                    _ = draft.Title;
                    _ = published;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterMoveDiagnosticId);
    }

    [Fact]
    public async Task ConditionalMove_UseAfterBranch_ReportsFE0201()
    {
        const string code = """
            using Ferrous;

            public sealed class Resource { public int Id => 1; }

            public static class Demo
            {
                public static void Consume([Consuming] Resource r) { }

                public static void Run(bool flag)
                {
                    var r = new Resource();
                    if (flag)
                    {
                        Consume(r);
                    }

                    _ = r.Id;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterPossibleMoveDiagnosticId);
    }

    [Fact]
    public async Task MoveInsideLoop_ReportsFE0201OnSecondIteration()
    {
        const string code = """
            using Ferrous;

            public sealed class Handle { }

            public static class Demo
            {
                public static void Close([Consuming] Handle h) { }

                public static void Run(int count)
                {
                    var h = new Handle();
                    for (int i = 0; i < count; i++)
                    {
                        Close(h);
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterPossibleMoveDiagnosticId);
    }

    [Fact]
    public async Task ReassignmentAfterMove_RevivesVariable()
    {
        const string code = """
            using Ferrous;

            public sealed class Packet { public int Size => 4; }

            public static class Demo
            {
                public static void Transmit([Consuming] Packet p) { }

                public static void Run()
                {
                    var p = new Packet();
                    Transmit(p);
                    p = new Packet();
                    _ = p.Size;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.DoesNotContain(diagnostics, d =>
            d.Id is OwnershipAnalyzer.UseAfterMoveDiagnosticId or OwnershipAnalyzer.UseAfterPossibleMoveDiagnosticId);
    }

    [Fact]
    public async Task ConsumingConstructorAndClosureCapture_ReportsFE0200()
    {
        const string code = """
            using System;
            using Ferrous;

            public sealed class Secret { public string Text => "shh"; }

            public sealed class Vault
            {
                public Vault([Consuming] Secret secret) { }
            }

            public static class Demo
            {
                public static Func<string> Run(Secret input)
                {
                    _ = new Vault(input);
                    return () => input.Text;
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(code);

        Assert.Single(diagnostics, d => d.Id == OwnershipAnalyzer.UseAfterMoveDiagnosticId);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(ConsumingAttribute).Assembly.Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "OwnershipTestAssembly",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new OwnershipAnalyzer()]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
