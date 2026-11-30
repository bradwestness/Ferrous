using System.Collections.Immutable;
using Ferrous.Guard;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class PedanticCodeFixTests
{
    [Fact]
    public async Task FE0400_ScaffoldsMissingEnumSwitchArms()
    {
        const string code = """
            public enum Color { Red, Green, Blue }

            public static class Demo
            {
                public static int Code(Color c) => c switch
                {
                    Color.Red => 1,
                };
            }
            """;

        string fixedCode = await ApplyFixAsync(code, PedanticAnalyzer.ExhaustiveEnumDiagnosticId);

        Assert.Contains("Color.Green", fixedCode, StringComparison.Ordinal);
        Assert.Contains("Color.Blue", fixedCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FE0401_ReplacesUnwrapWithUnwrapOrDefault()
    {
        const string code = """
            using Ferrous.Results;

            public static class Demo
            {
                public static int Run(Result<int, string> r) => r.Unwrap();
            }
            """;

        string fixedCode = await ApplyFixAsync(code, PedanticAnalyzer.UnwrapUsedDiagnosticId);

        Assert.Contains("r.UnwrapOr(default)", fixedCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FE0403_ConvertsCapturingDeferToStatefulStaticLambda()
    {
        const string code = """
            using Ferrous.Guard;

            public sealed class Handle { public void Release() { } }

            public static class Demo
            {
                public static void Run(Handle handle)
                {
                    using var guard = ScopeGuard.Defer(() => handle.Release());
                }
            }
            """;

        string fixedCode = await ApplyFixAsync(code, PedanticAnalyzer.CapturingScopeGuardClosureDiagnosticId);

        Assert.Contains("ScopeGuard.Defer(handle, static s => s.Release())", fixedCode, StringComparison.Ordinal);
    }

    private static async Task<string> ApplyFixAsync(string source, string diagnosticId)
    {
        using var workspace = new AdhocWorkspace();
        ProjectId projectId = ProjectId.CreateNewId();
        DocumentId docId = DocumentId.CreateNewId(projectId);

        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(ExhaustiveAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ScopeGuard).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Result<,>).Assembly.Location),
        ];

        Solution solution = workspace.CurrentSolution
            .AddProject(projectId, "CodeFixTest", "CodeFixTest", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(projectId, references)
            .AddDocument(docId, "Test.cs", source);

        Document document = solution.GetDocument(docId)!;
        Compilation compilation = (await document.Project.GetCompilationAsync())!;
        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new PedanticAnalyzer()]);
        ImmutableArray<Diagnostic> diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Diagnostic targetDiag = Assert.Single(diagnostics, d => d.Id == diagnosticId);

        var actions = new List<CodeAction>();
        var provider = new PedanticCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(
            document,
            targetDiag,
            (action, _) => actions.Add(action),
            CancellationToken.None));

        CodeAction fix = Assert.Single(actions);
        ImmutableArray<CodeActionOperation> ops = await fix.GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation applyOp = Assert.IsType<ApplyChangesOperation>(Assert.Single(ops));
        Document updatedDoc = applyOp.ChangedSolution.GetDocument(docId)!;
        return (await updatedDoc.GetTextAsync()).ToString();
    }
}
