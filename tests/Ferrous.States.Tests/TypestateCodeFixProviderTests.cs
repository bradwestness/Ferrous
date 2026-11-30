using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.States.Tests;

public sealed class TypestateCodeFixProviderTests
{
    [Fact]
    public async Task CodeFix_AddsConsumesSelfAttributeForFE0301()
    {
        const string source = """
            using Ferrous;

            [Typestate(IsInitial = true)]
            public sealed class Draft
            {
                public Published Publish() => new Published();
            }

            [Typestate]
            public sealed class Published { }
            """;

        string updated = await ApplyFixAsync(source);

        Assert.Contains("[ConsumesSelf]", updated, StringComparison.Ordinal);
        Assert.Contains("public Published Publish()", updated, StringComparison.Ordinal);
        Assert.Contains(TypestateAnalyzer.MissingConsumesSelfDiagnosticId, new TypestateCodeFixProvider().FixableDiagnosticIds);
        Assert.Contains(TypestateAnalyzer.DiscardedTransitionDiagnosticId, new TypestateCodeFixProvider().FixableDiagnosticIds);
        Assert.NotNull(new TypestateCodeFixProvider().GetFixAllProvider());
    }

    private static async Task<string> ApplyFixAsync(string source)
    {
        using var workspace = new AdhocWorkspace();
        MetadataReference[] references =
        [
            .. AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            MetadataReference.CreateFromFile(typeof(TypestateAttribute).Assembly.Location),
        ];

        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(references);

        Document document = project.AddDocument("Test.cs", SourceText.From(source));
        Compilation compilation = (await document.Project.GetCompilationAsync())!;
        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers([new TypestateAnalyzer()]);
        ImmutableArray<Diagnostic> diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();
        Diagnostic diag = Assert.Single(diagnostics, d => d.Id == TypestateAnalyzer.MissingConsumesSelfDiagnosticId);

        var provider = new TypestateCodeFixProvider();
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
