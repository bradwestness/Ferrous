using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.Annotations.Tests;

public sealed class MustUseCodeFixProviderTests
{
    [Fact]
    public async Task CodeFix_InsertsExplicitDiscardForFE0001()
    {
        const string source = """
            using Ferrous;

            public static class Demo
            {
                [MustUse]
                public static int Compute() => 42;

                public static void Run()
                {
                    Compute();
                }
            }
            """;

        string updated = await ApplyFixAsync(source);

        Assert.Contains("_ = Compute();", updated, StringComparison.Ordinal);
        Assert.Equal(MustUseAnalyzer.DiagnosticId, Assert.Single(new MustUseCodeFixProvider().FixableDiagnosticIds));
        Assert.NotNull(new MustUseCodeFixProvider().GetFixAllProvider());
    }

    private static async Task<string> ApplyFixAsync(string source)
    {
        using var workspace = new AdhocWorkspace();
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(MustUseAttribute).Assembly.Location),
        ];

        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(references);

        Document document = project.AddDocument("Test.cs", SourceText.From(source));
        Compilation compilation = (await document.Project.GetCompilationAsync())!;
        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new MustUseAnalyzer()]);
        ImmutableArray<Diagnostic> diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == MustUseAnalyzer.DiagnosticId);

        var provider = new MustUseCodeFixProvider();
        var actions = new List<CodeAction>();
        var context = new CodeFixContext(
            document,
            diag,
            (action, _) => actions.Add(action),
            CancellationToken.None);

        await provider.RegisterCodeFixesAsync(context);
        CodeAction fix = Assert.Single(actions);

        ImmutableArray<CodeActionOperation> operations = await fix.GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation apply = Assert.Single(operations.OfType<ApplyChangesOperation>());
        Document updatedDoc = apply.ChangedSolution.GetDocument(document.Id)!;
        SourceText updatedText = await updatedDoc.GetTextAsync();
        return updatedText.ToString();
    }
}
