using System.Collections.Immutable;
using Ferrous.CodeFixes;
using Ferrous.Concurrency;
using Ferrous.Results;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class V25CodeFixTests
{
    [Fact]
    public async Task ClippyAndConcurrencyCodeFixProvider_FixesFE0425_NeedlessCollect()
    {
        string fixedAny = await ApplyFixAsync(
            new ClippyAndConcurrencyCodeFixProvider(),
            "using System.Collections.Generic; using System.Linq; public class C { public bool F(IEnumerable<int> xs) => xs.ToList().Any(); }",
            FerrousDiagnostics.NeedlessCollectionAllocation,
            "xs.ToList().Any()");
        Assert.Contains("xs.Any()", fixedAny, StringComparison.Ordinal);
        Assert.DoesNotContain("ToList", fixedAny, StringComparison.Ordinal);

        string fixedLen = await ApplyFixAsync(
            new ClippyAndConcurrencyCodeFixProvider(),
            "using System.Collections.Generic; using System.Linq; public class C { public int F(IEnumerable<int> xs) => xs.ToArray().Length; }",
            FerrousDiagnostics.NeedlessCollectionAllocation,
            "xs.ToArray().Length");
        Assert.Contains("xs.Count()", fixedLen, StringComparison.Ordinal);

        string fixedCountGt0 = await ApplyFixAsync(
            new ClippyAndConcurrencyCodeFixProvider(),
            "using System.Collections.Generic; using System.Linq; public class C { public bool F(IEnumerable<int> xs) => xs.Count() > 0; }",
            FerrousDiagnostics.NeedlessCollectionAllocation,
            "xs.Count() > 0");
        Assert.Contains("xs.Any()", fixedCountGt0, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClippyAndConcurrencyCodeFixProvider_FixesFE0427_GuardedUnwrap()
    {
        const string okCode = """
            using Ferrous.Results;
            public class C
            {
                public int F(Result<int, string> r)
                {
                    if (r.IsOk) { return r.Unwrap(); }
                    return 0;
                }
            }
            """;
        string fixedOk = await ApplyFixAsync(new ClippyAndConcurrencyCodeFixProvider(), okCode, FerrousDiagnostics.UnnecessaryUnwrap, "r.Unwrap()");
        Assert.Contains("r.TryGetOk(out var value)", fixedOk, StringComparison.Ordinal);
        Assert.Contains("return value;", fixedOk, StringComparison.Ordinal);

        const string someCode = """
            using Ferrous.Results;
            public class C
            {
                public int F(Option<int> o)
                {
                    if (o.IsSome) { return o.Unwrap(); }
                    return 0;
                }
            }
            """;
        string fixedSome = await ApplyFixAsync(new ClippyAndConcurrencyCodeFixProvider(), someCode, FerrousDiagnostics.UnnecessaryUnwrap, "o.Unwrap()");
        Assert.Contains("o.TryGetValue(out var value)", fixedSome, StringComparison.Ordinal);
        Assert.Contains("return value;", fixedSome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClippyAndConcurrencyCodeFixProvider_FixesFE0503_DetachedTaskRun()
    {
        const string code = """
            using System.Threading.Tasks;
            using Ferrous.Concurrency;
            public class C
            {
                public async Task RunAsync()
                {
                    await using var myScope = new TaskScope();
                    _ = Task.Run(() => 42);
                    await myScope.WaitAllAsync();
                }
            }
            """;
        string fixedCode = await ApplyFixAsync(new ClippyAndConcurrencyCodeFixProvider(), code, FerrousDiagnostics.DetachedTaskInScope, "Task.Run(() => 42)");
        Assert.Contains("myScope.Spawn(_ => System.Threading.Tasks.Task.FromResult(42))", fixedCode, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PedanticCodeFixProvider_FE0400_ScaffoldsSwitchStatementAndClosedHierarchy()
    {
        const string enumStmt = """
            public enum Color { Red, Green, Blue }
            public class C
            {
                public int F(Color c)
                {
                    switch (c)
                    {
                        case Color.Red: return 1;
                    }
                    return 0;
                }
            }
            """;
        string fixedStmt = await ApplyFixAsync(new PedanticCodeFixProvider(), enumStmt, FerrousDiagnostics.NonExhaustiveSwitch, "switch (c)");
        Assert.Contains("case Color.Green:", fixedStmt, StringComparison.Ordinal);
        Assert.Contains("case Color.Blue:", fixedStmt, StringComparison.Ordinal);

        const string closedExpr = """
            using Ferrous;
            [Closed] public abstract record Shape;
            public sealed record Circle(double R) : Shape;
            public sealed record Square(double S) : Shape;
            public class C
            {
                public int F(Shape s) => s switch { Circle _ => 1 };
            }
            """;
        string fixedClosed = await ApplyFixAsync(new PedanticCodeFixProvider(), closedExpr, FerrousDiagnostics.NonExhaustiveSwitch, "s switch");
        Assert.Contains("Square _", fixedClosed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PedanticCodeFixProvider_FE0401_OffersMatchAndEarlyReturnPropagation()
    {
        const string code = """
            using Ferrous.Results;
            public class C
            {
                public Result<int, string> Process(Result<int, string> input)
                {
                    var val = input.Unwrap();
                    return Result<int, string>.Ok(val + 1);
                }
            }
            """;

        string fixedMatch = await ApplyFixAsync(
            new PedanticCodeFixProvider(),
            code,
            FerrousDiagnostics.UnwrapUsed,
            "input.Unwrap()",
            PedanticCodeFixProvider.ReplaceUnwrapWithMatchEquivalenceKey);
        Assert.Contains("input.Match(onOk:", fixedMatch, StringComparison.Ordinal);

        string fixedProp = await ApplyFixAsync(
            new PedanticCodeFixProvider(),
            code,
            FerrousDiagnostics.UnwrapUsed,
            "input.Unwrap()",
            PedanticCodeFixProvider.PropagateResultErrorEquivalenceKey);
        Assert.Contains("if (!input.TryGetOk(out var val))", fixedProp, StringComparison.Ordinal);
        Assert.Contains("return Result<int, string>.Err(", fixedProp, StringComparison.Ordinal);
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
            .Append(MetadataReference.CreateFromFile(typeof(TaskScope).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(ClosedAttribute).Assembly.Location))
            .ToList();

        Solution solution = workspace.CurrentSolution
            .AddProject(projectId, "TestProj", "TestProj", LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(projectId, refs)
            .AddDocument(docId, "Test.cs", SourceText.From(source));

        Document doc = solution.GetDocument(docId)!;
        SyntaxTree? tree = await doc.GetSyntaxTreeAsync();
        int idx = source.IndexOf(spanText, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Could not find '{spanText}' in test source.");
        var span = new TextSpan(idx, spanText.Length);

        var descriptor = new DiagnosticDescriptor(diagnosticId, diagnosticId, diagnosticId, "Test", DiagnosticSeverity.Warning, true);
        Diagnostic diagnostic = Diagnostic.Create(descriptor, Location.Create(tree!, span));

        var actions = new List<CodeAction>();
        var context = new CodeFixContext(doc, diagnostic, (a, _) => actions.Add(a), CancellationToken.None);
        await provider.RegisterCodeFixesAsync(context);

        CodeAction chosen = equivalenceKey is null
            ? Assert.Single(actions)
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
