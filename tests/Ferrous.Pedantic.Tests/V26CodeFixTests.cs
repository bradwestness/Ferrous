using System.Collections.Immutable;
using Ferrous.CodeFixes;
using Ferrous.Results;
using Ferrous.States;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class V26CodeFixTests
{
    [Fact]
    public async Task ExtendedSafetyCodeFixProvider_FixesAllSixDiagnostics()
    {
        string fixedLock = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "public class C { public void F() { lock (this) { } } }",
            FerrousDiagnostics.UnsafeLockTarget,
            "lock (this)");
        Assert.Contains("private readonly System.Threading.Lock _lock = new();", fixedLock, StringComparison.Ordinal);
        Assert.Contains("lock (_lock)", fixedLock, StringComparison.Ordinal);

        string fixedOpt = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "using Ferrous.Results; public class C { public object F(string? s) => s!; }",
            FerrousDiagnostics.NullForgivingOperator,
            "s!",
            ExtendedSafetyCodeFixProvider.NullForgivingOptionEquivalenceKey);
        Assert.Contains("Option.FromNullable(s)", fixedOpt, StringComparison.Ordinal);

        string fixedCatch = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "public class C { public void F() { try { } catch { } } }",
            FerrousDiagnostics.EmptyCatchBlock,
            "catch { }");
        Assert.Contains("throw;", fixedCatch, StringComparison.Ordinal);

        string fixedReadOnly = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "public struct S { public int X; public int GetX() => X; } public class C { private readonly S _s; public int F() => _s.GetX(); }",
            FerrousDiagnostics.DefensiveStructCopy,
            "_s.GetX()");
        Assert.Contains("readonly int GetX()", fixedReadOnly, StringComparison.Ordinal);

        string fixedFloat = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "public class C { public bool F(double a, double b) => a == b; }",
            FerrousDiagnostics.FloatingPointEquality,
            "a == b");
        Assert.Contains("System.Math.Abs(a - b) <= 1e-9", fixedFloat, StringComparison.Ordinal);

        string fixedImmutable = await ApplyFixAsync(
            new ExtendedSafetyCodeFixProvider(),
            "using System.Collections.Generic; using System.Collections.Immutable; public record Dto { public List<int> Items { get; init; } = default!; }",
            FerrousDiagnostics.MutableCollectionProperty,
            "Items");
        Assert.Contains("ImmutableArray<int>", fixedImmutable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypestateAndPedanticProviders_FixFE0302_AndFE0408Await()
    {
        string fixedTypestate = await ApplyFixAsync(
            new TypestateCodeFixProvider(),
            "public class C { public void F(object d) { d.ToString(); } }",
            FerrousDiagnostics.DiscardedTypestateTransition,
            "d.ToString();");
        Assert.Contains("var next = d.ToString();", fixedTypestate, StringComparison.Ordinal);

        string fixedAwait = await ApplyFixAsync(
            new PedanticCodeFixProvider(),
            "using System.Threading.Tasks; public class C { public void Go() { Task.Delay(1); } }",
            FerrousDiagnostics.UnawaitedTask,
            "Task.Delay(1);",
            PedanticCodeFixProvider.AwaitUnawaitedTaskEquivalenceKey);
        Assert.Contains("async Task Go()", fixedAwait, StringComparison.Ordinal);
        Assert.Contains("await Task.Delay(1);", fixedAwait, StringComparison.Ordinal);
    }

    private static async Task<string> ApplyFixAsync(
        CodeFixProvider provider,
        string source,
        string diagnosticId,
        string spanText,
        string? equivalenceKey = null)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var docId = DocumentId.CreateNewId(projectId);

        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Result<,>).Assembly.Location))
            .ToList();

        Solution solution = workspace.CurrentSolution
            .AddProject(projectId, "V26FixTest", "V26FixTest", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(projectId, refs)
            .AddDocument(docId, "Test.cs", SourceText.From(source));

        Document doc = solution.GetDocument(docId)!;
        SyntaxTree? tree = await doc.GetSyntaxTreeAsync();
        int idx = source.IndexOf(spanText, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Could not find '{spanText}' in source.");
        var span = new TextSpan(idx, spanText.Length);

        var descriptor = new DiagnosticDescriptor(diagnosticId, diagnosticId, diagnosticId, "Test", DiagnosticSeverity.Warning, true);
        Diagnostic diagnostic = Diagnostic.Create(descriptor, Location.Create(tree!, span));

        var actions = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(doc, diagnostic, (a, _) => actions.Add(a), CancellationToken.None));

        CodeAction chosen = equivalenceKey is null
            ? actions[0]
            : actions.Single(a => a.EquivalenceKey == equivalenceKey);

        ImmutableArray<CodeActionOperation> ops = await chosen.GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation applyOp = ops.OfType<ApplyChangesOperation>().Single();
        Document updatedDoc = applyOp.ChangedSolution.GetDocument(docId)!;
        string updatedText = (await updatedDoc.GetTextAsync()).ToString();

        // Round-trip verification: fixed code must compile cleanly with 0 C# errors and 0 remaining instances of diagnosticId.
        Ferrous.Testing.CompileResult recheck = Ferrous.Testing.CompileAssert.Succeeds(updatedText);
        Assert.DoesNotContain(recheck.Diagnostics, d => d.Id == diagnosticId);

        return updatedText;
    }
}
